using System.Windows;
using System.Windows.Media;

namespace BetterNotes.App.Theming;

public sealed record AppTheme(
    string Id,
    string Name,
    string Subtitle,
    bool IsLight,
    string BgDarkest,
    string BgRibbon,
    string BgPagesPane,
    string BgInput,
    string BgHover,
    string BgActive,
    string BgCard,
    string Border,
    string TextPrimary,
    string TextMuted,
    string Accent,
    string AccentOutlineBg,
    string AccentOutlineBorder,
    string AccentHoverBg);

public static class ThemeManager
{
    public static IReadOnlyList<AppTheme> BuiltInThemes { get; } =
    [
        new AppTheme(
            Id: "onenote-dark",
            Name: "OneNote Dark",
            Subtitle: "Classic obsidian & violet",
            IsLight: false,
            BgDarkest: "#141414",
            BgRibbon: "#1F1F1F",
            BgPagesPane: "#202020",
            BgInput: "#26262A",
            BgHover: "#2E2E32",
            BgActive: "#34343A",
            BgCard: "#232328",
            Border: "#2E2E34",
            TextPrimary: "#F3F4F6",
            TextMuted: "#9CA3AF",
            Accent: "#A78BFA",
            AccentOutlineBg: "#231D30",
            AccentOutlineBorder: "#7C3AED",
            AccentHoverBg: "#312647"),

        new AppTheme(
            Id: "clean-light",
            Name: "Clean Light",
            Subtitle: "Crisp Windows 11 daylight",
            IsLight: true,
            BgDarkest: "#ECEDF1",
            BgRibbon: "#FFFFFF",
            BgPagesPane: "#F5F6F9",
            BgInput: "#FFFFFF",
            BgHover: "#E2E5EC",
            BgActive: "#D8DCE6",
            BgCard: "#FFFFFF",
            Border: "#D4D8E1",
            TextPrimary: "#111827",
            TextMuted: "#6B7280",
            Accent: "#7C3AED",
            AccentOutlineBg: "#F3EEFF",
            AccentOutlineBorder: "#7C3AED",
            AccentHoverBg: "#E8DEFF"),

        new AppTheme(
            Id: "nord-frost",
            Name: "Nord Frost",
            Subtitle: "Arctic slate & glacier cyan",
            IsLight: false,
            BgDarkest: "#1E2430",
            BgRibbon: "#262E3D",
            BgPagesPane: "#293242",
            BgInput: "#313B4E",
            BgHover: "#364156",
            BgActive: "#3E4B63",
            BgCard: "#2B3446",
            Border: "#3A455A",
            TextPrimary: "#ECEFF4",
            TextMuted: "#9AA7BC",
            Accent: "#88C0D0",
            AccentOutlineBg: "#253A44",
            AccentOutlineBorder: "#5E9EB0",
            AccentHoverBg: "#2E4B59"),

        new AppTheme(
            Id: "catppuccin-mocha",
            Name: "Catppuccin Mocha",
            Subtitle: "Cozy midnight & pastel mauve",
            IsLight: false,
            BgDarkest: "#181825",
            BgRibbon: "#1E1E2E",
            BgPagesPane: "#222234",
            BgInput: "#2A2A3E",
            BgHover: "#313244",
            BgActive: "#3B3C52",
            BgCard: "#26263A",
            Border: "#36374D",
            TextPrimary: "#CDD6F4",
            TextMuted: "#9399B2",
            Accent: "#CBA6F7",
            AccentOutlineBg: "#2C243D",
            AccentOutlineBorder: "#B48EF0",
            AccentHoverBg: "#392F50"),

        new AppTheme(
            Id: "matcha-light",
            Name: "Matcha Sage",
            Subtitle: "Warm paper & botanical green",
            IsLight: true,
            BgDarkest: "#E8E4DC",
            BgRibbon: "#F7F5F0",
            BgPagesPane: "#F0EDE6",
            BgInput: "#FCFBF8",
            BgHover: "#DFDAD0",
            BgActive: "#D4CFC3",
            BgCard: "#FAF8F4",
            Border: "#CFC9BC",
            TextPrimary: "#1F2922",
            TextMuted: "#5F6B62",
            Accent: "#2D6A4F",
            AccentOutlineBg: "#E4EFE9",
            AccentOutlineBorder: "#2D6A4F",
            AccentHoverBg: "#D3E6DC"),

        new AppTheme(
            Id: "rose-pine",
            Name: "Rosé Pine",
            Subtitle: "Velvet dusk & rose gold",
            IsLight: false,
            BgDarkest: "#191724",
            BgRibbon: "#1F1D2E",
            BgPagesPane: "#242136",
            BgInput: "#2C2840",
            BgHover: "#332E4A",
            BgActive: "#3D3759",
            BgCard: "#26233A",
            Border: "#393552",
            TextPrimary: "#E0DEF4",
            TextMuted: "#908CAA",
            Accent: "#EBBCBA",
            AccentOutlineBg: "#382834",
            AccentOutlineBorder: "#D69C9A",
            AccentHoverBg: "#483342")
    ];

    public static AppTheme Current { get; private set; } = BuiltInThemes[0];

    public static AppTheme GetById(string? id)
    {
        return BuiltInThemes.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? BuiltInThemes[0];
    }

    public static void ApplyTheme(string? themeId)
    {
        var theme = GetById(themeId);
        Current = theme;

        var res = Application.Current?.Resources;
        if (res == null) return;

        res["BgDarkest"] = MakeBrush(theme.BgDarkest);
        res["BgRibbon"] = MakeBrush(theme.BgRibbon);
        res["BgPagesPane"] = MakeBrush(theme.BgPagesPane);
        res["BgInputDark"] = MakeBrush(theme.BgInput);
        res["BgHoverDark"] = MakeBrush(theme.BgHover);
        res["BgActiveDark"] = MakeBrush(theme.BgActive);
        res["BgCardDark"] = MakeBrush(theme.BgCard);
        res["BorderDark"] = MakeBrush(theme.Border);
        res["TextPrimaryDark"] = MakeBrush(theme.TextPrimary);
        res["TextMutedDark"] = MakeBrush(theme.TextMuted);
        res["OneNotePurple"] = MakeBrush(theme.Accent);
        res["OneNotePurpleBorder"] = MakeBrush(theme.AccentOutlineBorder);
        res["AccentOutlineBg"] = MakeBrush(theme.AccentOutlineBg);
        res["AccentHoverBg"] = MakeBrush(theme.AccentHoverBg);
    }

    public static SolidColorBrush MakeBrush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static bool IsColorDark(uint argb)
    {
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        double luminance = (0.299 * r) + (0.587 * g) + (0.114 * b);
        return luminance < 140.0;
    }
}
