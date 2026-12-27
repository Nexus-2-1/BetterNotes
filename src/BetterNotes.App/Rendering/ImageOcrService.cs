using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace BetterNotes.App.Rendering;

public readonly record struct ImageOcrWord(
    string Text,
    double NormLeft,
    double NormTop,
    double NormRight,
    double NormBottom);

public sealed record ImageOcrResult(
    string FullText,
    IReadOnlyList<ImageOcrWord> Words);

/// <summary>
/// Built-in Windows 10/11 OCR service (Windows.Media.Ocr) for embedded images.
/// Extracts searchable full text and normalized word bounding boxes cached by asset ID.
/// </summary>
public sealed class ImageOcrService
{
    public static ImageOcrService Shared { get; } = new();

    private readonly ConcurrentDictionary<string, ImageOcrResult> _cache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<ImageOcrResult> RecognizeAsync(string cacheKey, byte[]? imageBytes)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || imageBytes == null || imageBytes.Length == 0)
        {
            return new ImageOcrResult(string.Empty, []);
        }

        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null)
            {
                return new ImageOcrResult(string.Empty, []);
            }

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(imageBytes.AsBuffer());
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            {
                return new ImageOcrResult(string.Empty, []);
            }

            using var softBmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var ocrResult = await engine.RecognizeAsync(softBmp);

            double imgW = decoder.PixelWidth;
            double imgH = decoder.PixelHeight;
            var words = new List<ImageOcrWord>();

            foreach (var line in ocrResult.Lines)
            {
                foreach (var w in line.Words)
                {
                    var r = w.BoundingRect;
                    words.Add(new ImageOcrWord(
                        w.Text,
                        Math.Clamp(r.X / imgW, 0.0, 1.0),
                        Math.Clamp(r.Y / imgH, 0.0, 1.0),
                        Math.Clamp((r.X + r.Width) / imgW, 0.0, 1.0),
                        Math.Clamp((r.Y + r.Height) / imgH, 0.0, 1.0)));
                }
            }

            var result = new ImageOcrResult(ocrResult.Text ?? string.Empty, words);
            if (_cache.Count > 256) _cache.Clear();
            _cache[cacheKey] = result;
            return result;
        }
        catch
        {
            return new ImageOcrResult(string.Empty, []);
        }
    }

    public ImageOcrResult RecognizeSync(string cacheKey, byte[]? imageBytes)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || imageBytes == null || imageBytes.Length == 0)
        {
            return new ImageOcrResult(string.Empty, []);
        }
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }
        try
        {
            return Task.Run(() => RecognizeAsync(cacheKey, imageBytes)).GetAwaiter().GetResult();
        }
        catch
        {
            return new ImageOcrResult(string.Empty, []);
        }
    }

    public static WorldRect ToWorldRect(ImagePlacement img, ImageOcrWord word)
    {
        double left = img.X + (word.NormLeft * img.Width);
        double top = img.Y + (word.NormTop * img.Height);
        double right = img.X + (word.NormRight * img.Width);
        double bottom = img.Y + (word.NormBottom * img.Height);
        return new WorldRect(left, top, right, bottom);
    }

    public static List<List<WorldRect>> FindMatchingPhraseRects(ImagePlacement img, ImageOcrResult ocr, string query)
    {
        var matches = new List<List<WorldRect>>();
        if (string.IsNullOrWhiteSpace(query) || ocr.Words.Count == 0) return matches;

        var terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return matches;

        if (terms.Length == 1)
        {
            string term = terms[0];
            foreach (var w in ocr.Words)
            {
                if (w.Text.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add([ToWorldRect(img, w)]);
                }
            }
            return matches;
        }

        // Multi-word phrase search: emit ONE grouped match per contiguous phrase occurrence
        int count = ocr.Words.Count;
        int len = terms.Length;
        for (int i = 0; i <= count - len; i++)
        {
            bool allMatch = true;
            for (int k = 0; k < len; k++)
            {
                string wordText = ocr.Words[i + k].Text;
                string term = terms[k];
                bool ok;
                if (k == 0)
                {
                    ok = wordText.EndsWith(term, StringComparison.OrdinalIgnoreCase) ||
                         wordText.Equals(term, StringComparison.OrdinalIgnoreCase) ||
                         wordText.Trim('(', '"', '\'', '[', '{').Equals(term, StringComparison.OrdinalIgnoreCase);
                }
                else if (k == len - 1)
                {
                    ok = wordText.StartsWith(term, StringComparison.OrdinalIgnoreCase) ||
                         wordText.TrimEnd('.', ',', ';', ':', '!', '?', ')', '"', '\'', ']', '}').StartsWith(term, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    ok = wordText.Equals(term, StringComparison.OrdinalIgnoreCase) ||
                         wordText.Trim('.', ',', ';', ':', '!', '?', '(', ')', '"', '\'').Equals(term, StringComparison.OrdinalIgnoreCase);
                }

                if (!ok)
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                var group = new List<WorldRect>(len);
                for (int k = 0; k < len; k++)
                {
                    group.Add(ToWorldRect(img, ocr.Words[i + k]));
                }
                matches.Add(group);
                i += len - 1;
            }
        }
        return matches;
    }
}
