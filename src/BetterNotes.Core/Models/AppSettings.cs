namespace BetterNotes.Core.Models;

public enum NavigationLayoutMode
{
    LeftVertical = 0,
    RightVertical = 1,
    TopSectionsLeftPages = 2,
    TopSectionsRightPages = 3
}

public enum PagesPanePosition
{
    Left = 0,
    Right = 1
}

public enum SectionsPanePosition
{
    Left = 0,
    Right = 1,
    Top = 2
}

/// <summary>
/// Persisted application-wide settings (theme skin, independent layout positions, defaults, and preferences).
/// </summary>
public sealed class AppSettings
{
    public string ThemeId { get; set; } = "onenote-dark";
    public string LanguageCode { get; set; } = "en";
    public NavigationLayoutMode LayoutMode { get; set; } = NavigationLayoutMode.LeftVertical;
    public PagesPanePosition PagesPosition { get; set; } = PagesPanePosition.Left;
    public SectionsPanePosition SectionsPosition { get; set; } = SectionsPanePosition.Left;
    public bool HasIndependentLayoutSettings { get; set; }
    public double NotebooksPaneWidth { get; set; } = 205.0;
    public double PagesPaneWidth { get; set; } = 215.0;
    public PaperBackground DefaultBackground { get; set; } = PaperBackground.Blank;
    public PageLayoutMode DefaultPageLayout { get; set; } = PageLayoutMode.Infinite;
    public List<SavedStamp> SavedStamps { get; set; } = [];
    public double DefaultBackgroundSpacing { get; set; } = 28.0;
    public uint DefaultBackgroundLineColorArgb { get; set; } = 0xFF93C5FDu;
    public uint DefaultPagePaperColorArgb { get; set; } = 0xFFFFFFFFu;
    public bool AutoNamePageFromPdf { get; set; } = true;
    public bool EnableHandwritingSearch { get; set; } = true;
    public bool EnableScratchOutGesture { get; set; } = true;
    public bool EnableHoldToShape { get; set; } = true;
    public bool LockPanToSingleAxis { get; set; } = true;
    public bool SelectAllLayers { get; set; } = false;
    public bool EraseAllLayers { get; set; } = false;
    public uint LaserColorArgb { get; set; } = 0xFFEF4444u;
    public bool LaserHoldAfterLift { get; set; }
    public double DefaultTodoWidth { get; set; } = 280.0;
    public double DefaultTodoHeight { get; set; } = 240.0;
    public double DefaultTodoContentScale { get; set; } = 1.0;
    public double DefaultStopwatchWidth { get; set; } = 236.0;
    public double DefaultStopwatchHeight { get; set; } = 126.0;
    public double DefaultStopwatchContentScale { get; set; } = 1.0;
    public const string DefaultGitHubUpdateRepo = "Nexus-2-1/BetterNotes";

    public bool EnableAutoBeautifyWhileWriting { get; set; }
    public bool BeautifyUseFontRewrite { get; set; }
    /// <summary>0 = Refine, 1 = Vector Font, 2 = ONNX Synth, 3 = Token Means, 4 = DTW Font (#3), 5 = ONNX Denoiser (#4).</summary>
    public int BeautifyMode { get; set; } = 5;
    public double BeautifyDefaultStrength { get; set; } = 0.80;
    public string? BeautifyModelPath { get; set; }
    public string BeautifyFontStyle { get; set; } = "natural-script";
    public bool BeautifyLearnMyStyle { get; set; } = true;
    public bool BeautifyPreserveUserSlant { get; set; }
    public string GitHubUpdateRepo { get; set; } = DefaultGitHubUpdateRepo;
    public bool AutoCheckUpdatesOnStartup { get; set; } = true;
    public string? LastDownloadedModelReleaseTag { get; set; }
    public string? LastOpenedNotebookId { get; set; }
    public string? LastOpenedSectionId { get; set; }
    public string? LastOpenedPageId { get; set; }

    public void NormalizeWidgetDefaults()
    {
        NotebooksPaneWidth = NormalizeFinite(NotebooksPaneWidth, 205.0, 130.0, 480.0);
        PagesPaneWidth = NormalizeFinite(PagesPaneWidth, 215.0, 140.0, 520.0);
        DefaultTodoWidth = NormalizeFinite(DefaultTodoWidth, 280.0, 210.0, 760.0);
        DefaultTodoHeight = NormalizeFinite(DefaultTodoHeight, 240.0, 155.0, 760.0);
        DefaultTodoContentScale = NormalizeFinite(DefaultTodoContentScale, 1.0, 0.25, 3.2);
        DefaultStopwatchWidth = NormalizeFinite(DefaultStopwatchWidth, 236.0, 180.0, 760.0);
        DefaultStopwatchHeight = NormalizeFinite(DefaultStopwatchHeight, 126.0, 104.0, 760.0);
        DefaultStopwatchContentScale = NormalizeFinite(DefaultStopwatchContentScale, 1.0, 0.25, 3.2);
    }

    private static double NormalizeFinite(double value, double fallback, double min, double max)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0.0)
        {
            return fallback;
        }
        return Math.Clamp(value, min, max);
    }

    public void EnsureLayoutNormalized()
    {
        if (HasIndependentLayoutSettings) return;
        switch (LayoutMode)
        {
            case NavigationLayoutMode.RightVertical:
                SectionsPosition = SectionsPanePosition.Right;
                PagesPosition = PagesPanePosition.Right;
                break;
            case NavigationLayoutMode.TopSectionsLeftPages:
                SectionsPosition = SectionsPanePosition.Top;
                PagesPosition = PagesPanePosition.Left;
                break;
            case NavigationLayoutMode.TopSectionsRightPages:
                SectionsPosition = SectionsPanePosition.Top;
                PagesPosition = PagesPanePosition.Right;
                break;
            default:
                SectionsPosition = SectionsPanePosition.Left;
                PagesPosition = PagesPanePosition.Left;
                break;
        }
        HasIndependentLayoutSettings = true;
    }
}
