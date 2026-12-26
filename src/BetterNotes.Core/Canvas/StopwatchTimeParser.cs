using System.Globalization;
using System.Text.RegularExpressions;

namespace BetterNotes.Core.Canvas;

/// <summary>
/// Parses and formats human-entered stopwatch durations such as
/// <c>05:30</c>, <c>12:34.5</c>, <c>1:05:30</c>, <c>90</c>, <c>45.5s</c>, <c>15m</c>, or <c>1h30m20s</c>.
/// </summary>
public static partial class StopwatchTimeParser
{
    public const long MaxElapsedMs = 359_999_900L; // 99:59:59.9

    public static string FormatElapsed(long totalMs)
    {
        if (totalMs < 0) totalMs = 0;
        var ts = TimeSpan.FromMilliseconds(totalMs);
        int tenths = (int)((totalMs % 1000) / 100);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{tenths}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{tenths}";
    }

    public static bool TryParse(string? input, out long elapsedMs)
    {
        elapsedMs = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string s = input.Trim().Replace(',', '.');

        // 1. Colon-separated format: MM:SS(.fff) or H:MM:SS(.fff)
        if (s.Contains(':'))
        {
            string[] parts = s.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length is < 2 or > 3) return false;

            if (parts.Length == 2)
            {
                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long mins) || mins < 0)
                    return false;
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double secs) || secs < 0 || !double.IsFinite(secs))
                    return false;
                double totalMs = (mins * 60_000.0) + (secs * 1000.0);
                elapsedMs = (long)Math.Clamp(Math.Round(totalMs), 0.0, MaxElapsedMs);
                return true;
            }
            else
            {
                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long hrs) || hrs < 0)
                    return false;
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long mins) || mins < 0)
                    return false;
                if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double secs) || secs < 0 || !double.IsFinite(secs))
                    return false;
                double totalMs = (hrs * 3_600_000.0) + (mins * 60_000.0) + (secs * 1000.0);
                elapsedMs = (long)Math.Clamp(Math.Round(totalMs), 0.0, MaxElapsedMs);
                return true;
            }
        }

        // 2. Unit-suffixed shorthand: e.g. "1h30m", "15m 20s", "45.5s", "2h"
        var matches = UnitTokenRegex().Matches(s);
        if (matches.Count > 0)
        {
            // Ensure no stray unparsed letters remain
            string stripped = UnitTokenRegex().Replace(s, string.Empty).Trim();
            if (stripped.Length == 0)
            {
                double totalMs = 0.0;
                foreach (Match m in matches)
                {
                    if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val < 0)
                        return false;
                    string unit = m.Groups[2].Value.ToLowerInvariant();
                    totalMs += unit switch
                    {
                        "h" => val * 3_600_000.0,
                        "m" => val * 60_000.0,
                        "s" => val * 1000.0,
                        _ => 0.0
                    };
                }
                elapsedMs = (long)Math.Clamp(Math.Round(totalMs), 0.0, MaxElapsedMs);
                return true;
            }
        }

        // 3. Plain number interpreted as seconds (e.g. "90" -> 01:30.0, "12.5" -> 00:12.5)
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double plainSecs) &&
            plainSecs >= 0 && double.IsFinite(plainSecs))
        {
            elapsedMs = (long)Math.Clamp(Math.Round(plainSecs * 1000.0), 0.0, MaxElapsedMs);
            return true;
        }

        return false;
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*([hmsHMS])")]
    private static partial Regex UnitTokenRegex();
}
