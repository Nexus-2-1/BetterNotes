namespace BetterNotes.Core.Import;

public enum DroppedFileKind
{
    Unsupported = 0,
    Pdf = 1,
    Image = 2,
    OneNote = 3,
    BetterNotes = 4,
    Video = 5,
    Audio = 6
}

/// <summary>
/// Classifies external OS files dragged and dropped onto BetterNotes.
/// </summary>
public static class DropFileClassifier
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".ico"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".wmv", ".mov", ".avi", ".mkv", ".webm", ".m4v"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".m4a", ".wma", ".aac", ".ogg", ".flac"
    };

    public static DroppedFileKind Classify(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return DroppedFileKind.Unsupported;
        }

        string ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
        {
            return DroppedFileKind.Unsupported;
        }

        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return DroppedFileKind.Pdf;
        }

        if (ImageExtensions.Contains(ext))
        {
            return DroppedFileKind.Image;
        }

        if (VideoExtensions.Contains(ext))
        {
            return DroppedFileKind.Video;
        }

        if (AudioExtensions.Contains(ext))
        {
            return DroppedFileKind.Audio;
        }

        if (ext.Equals(".one", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".onepkg", StringComparison.OrdinalIgnoreCase))
        {
            return DroppedFileKind.OneNote;
        }

        if (ext.Equals(".notes", StringComparison.OrdinalIgnoreCase))
        {
            return DroppedFileKind.BetterNotes;
        }

        return DroppedFileKind.Unsupported;
    }

    public static bool IsSupported(string? filePath) => Classify(filePath) != DroppedFileKind.Unsupported;
}
