using System.Collections.Concurrent;
using System.Text;
using BetterNotes.Core.Models;
using SkiaSharp;

namespace BetterNotes.App.Rendering;

/// <summary>
/// Lightweight, zero-dependency native SkiaSharp LaTeX/math layout & vector renderer.
/// Supports fractions (\frac{a}{b}), roots (\sqrt{x}, \sqrt[n]{x}), superscripts/subscripts (x^{2}_i),
/// big operators (\sum, \int, \prod, \lim), matrices (\begin{pmatrix}...\end{pmatrix}), accents (\vec, \hat, \bar),
/// and full Greek & mathematical symbol tables — rendering crisply on both the live canvas and PDF exports.
/// </summary>
public static class MathFormulaRenderer
{
    private const float PadX = 10f;
    private const float PadY = 7f;

    private static readonly SKTypeface RegularMathFont =
        SKTypeface.FromFamilyName("Cambria Math")
        ?? SKTypeface.FromFamilyName("Cambria")
        ?? SKTypeface.FromFamilyName("Segoe UI Symbol")
        ?? SKTypeface.Default;

    private static readonly SKTypeface ItalicMathFont =
        SKTypeface.FromFamilyName("Cambria", SKFontStyle.Italic)
        ?? SKTypeface.FromFamilyName("Georgia", SKFontStyle.Italic)
        ?? RegularMathFont;

    private static readonly SKTypeface BoldMathFont =
        SKTypeface.FromFamilyName("Cambria", SKFontStyle.Bold)
        ?? SKTypeface.FromFamilyName("Georgia", SKFontStyle.Bold)
        ?? RegularMathFont;

    private static readonly SKTypeface BoldItalicMathFont =
        SKTypeface.FromFamilyName("Cambria", SKFontStyle.BoldItalic)
        ?? SKTypeface.FromFamilyName("Georgia", SKFontStyle.BoldItalic)
        ?? BoldMathFont;

    private static readonly ConcurrentDictionary<(string Family, bool Bold, bool Italic), SKTypeface> CustomTypefaceCache = new();

    private readonly record struct MathRenderStyle(string FontFamily, bool Bold, bool ForceItalic)
    {
        public static MathRenderStyle Default => new("Cambria Math", false, false);

        public static MathRenderStyle FromEquation(EquationNote eq) => new(
            string.IsNullOrWhiteSpace(eq.FontFamily) ? "Cambria Math" : eq.FontFamily.Trim(),
            eq.Bold,
            eq.Italic);
    }

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        // Greek lowercase
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ",
        ["epsilon"] = "ε", ["varepsilon"] = "ε", ["zeta"] = "ζ", ["eta"] = "η",
        ["theta"] = "θ", ["vartheta"] = "ϑ", ["iota"] = "ι", ["kappa"] = "κ",
        ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν", ["xi"] = "ξ",
        ["pi"] = "π", ["rho"] = "ρ", ["sigma"] = "σ", ["tau"] = "τ",
        ["upsilon"] = "υ", ["phi"] = "φ", ["varphi"] = "ϕ", ["chi"] = "χ",
        ["psi"] = "ψ", ["omega"] = "ω",
        // Greek uppercase
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ",
        ["Xi"] = "Ξ", ["Pi"] = "Π", ["Sigma"] = "Σ", ["Phi"] = "Φ",
        ["Psi"] = "Ψ", ["Omega"] = "Ω",
        // Operators & relations
        ["pm"] = "±", ["mp"] = "∓", ["times"] = "×", ["cdot"] = "·", ["div"] = "÷",
        ["ast"] = "∗", ["star"] = "⋆", ["circ"] = "∘", ["bullet"] = "•",
        ["le"] = "≤", ["leq"] = "≤", ["ge"] = "≥", ["geq"] = "≥",
        ["neq"] = "≠", ["ne"] = "≠", ["approx"] = "≈", ["equiv"] = "≡",
        ["sim"] = "∼", ["simeq"] = "≃", ["cong"] = "≅", ["propto"] = "∝",
        ["infty"] = "∞", ["partial"] = "∂", ["nabla"] = "∇",
        ["in"] = "∈", ["notin"] = "∉", ["subset"] = "⊂", ["subseteq"] = "⊆",
        ["supset"] = "⊃", ["supseteq"] = "⊇", ["cup"] = "∪", ["cap"] = "∩",
        ["emptyset"] = "∅", ["forall"] = "∀", ["exists"] = "∃", ["neg"] = "¬",
        ["land"] = "∧", ["lor"] = "∨", ["therefore"] = "∴", ["because"] = "∵",
        ["to"] = "→", ["rightarrow"] = "→", ["leftarrow"] = "←", ["leftrightarrow"] = "↔",
        ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐", ["Leftrightarrow"] = "⇔", ["mapsto"] = "↦",
        ["angle"] = "∠", ["perp"] = "⊥", ["parallel"] = "∥", ["degree"] = "°",
        ["ldots"] = "…", ["cdots"] = "⋯", ["vdots"] = "⋮",
        ["sum"] = "∑", ["prod"] = "∏", ["int"] = "∫", ["iint"] = "∬", ["oint"] = "∮",
        ["mathbbR"] = "ℝ", ["mathbbN"] = "ℕ", ["mathbbZ"] = "ℤ", ["mathbbC"] = "ℂ", ["mathbbQ"] = "ℚ"
    };

    private static readonly HashSet<string> BigOperators = ["sum", "prod", "int", "iint", "oint", "lim"];
    private static readonly HashSet<string> UprightFunctions =
        ["sin", "cos", "tan", "cot", "sec", "csc", "arcsin", "arccos", "arctan", "sinh", "cosh", "tanh", "log", "ln", "exp", "lim", "det", "max", "min", "arg", "deg", "gcd", "mod"];

    private abstract record MathNode;
    private sealed record RowNode(List<MathNode> Children) : MathNode;
    private sealed record TextNodeMath(string Text, bool Italic, bool IsBigOp = false) : MathNode;
    private sealed record FracNode(MathNode Num, MathNode Den) : MathNode;
    private sealed record SqrtNode(MathNode Body, MathNode? Index) : MathNode;
    private sealed record ScriptNode(MathNode Base, MathNode? Sub, MathNode? Sup) : MathNode;
    private sealed record AccentNode(MathNode Body, string Kind) : MathNode;
    private sealed record MatrixNode(List<List<MathNode>> Rows, string LeftDelim, string RightDelim) : MathNode;

    private readonly record struct LayoutBox(float Width, float Ascent, float Descent)
    {
        public float Height => Ascent + Descent;
    }

    public static (double Width, double Height) MeasureEquation(EquationNote eq)
        => MeasureEquation(eq.Latex, eq.FontSize, eq.FontFamily, eq.Bold, eq.Italic);

    public static (double Width, double Height) MeasureEquation(
        string latex,
        double fontSize,
        string? fontFamily = null,
        bool bold = false,
        bool forceItalic = false)
    {
        float fs = (float)Math.Clamp(fontSize, 8.0, 144.0);
        var style = new MathRenderStyle(string.IsNullOrWhiteSpace(fontFamily) ? "Cambria Math" : fontFamily.Trim(), bold, forceItalic);
        var ast = Parse(string.IsNullOrWhiteSpace(latex) ? "x" : latex);
        var box = MeasureNode(ast, fs, style);
        double w = Math.Max(48.0, box.Width + (PadX * 2f));
        double h = Math.Max(30.0, box.Height + (PadY * 2f));
        return (w, h);
    }

    public static void DrawEquationNote(SKCanvas canvas, EquationNote eq)
    {
        var boxRect = new SKRect(
            (float)eq.X,
            (float)eq.Y,
            (float)(eq.X + Math.Max(36.0, eq.Width)),
            (float)(eq.Y + Math.Max(24.0, eq.Height)));

        bool rotated = Math.Abs(eq.RotationDegrees) > 0.05;
        if (rotated)
        {
            canvas.Save();
            canvas.RotateDegrees((float)eq.RotationDegrees, boxRect.MidX, boxRect.MidY);
        }

        float radius = (float)Math.Clamp(eq.CornerRadius, 0.0, 40.0);
        if ((eq.BackgroundColorArgb >> 24) > 0)
        {
            using var bgPaint = new SKPaint
            {
                Color = new SKColor(eq.BackgroundColorArgb),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            canvas.DrawRoundRect(boxRect, radius, radius, bgPaint);
        }

        if ((eq.BorderColorArgb >> 24) > 0)
        {
            float borderThickness = (float)Math.Clamp(eq.BorderThickness > 0 ? eq.BorderThickness : 1.4, 0.5, 12.0);
            using var borderPaint = new SKPaint
            {
                Color = new SKColor(eq.BorderColorArgb),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = borderThickness,
                IsAntialias = true
            };
            canvas.DrawRoundRect(boxRect, radius, radius, borderPaint);
        }

        string latex = string.IsNullOrWhiteSpace(eq.Latex) ? "f(x)" : eq.Latex;
        float fs = (float)Math.Clamp(eq.FontSize, 8.0, 144.0);
        var style = MathRenderStyle.FromEquation(eq);
        var ast = Parse(latex);
        var layout = MeasureNode(ast, fs, style);

        float drawX = eq.Alignment switch
        {
            TextAlignmentKind.Left => (float)eq.X + PadX,
            TextAlignmentKind.Right => MathF.Max((float)eq.X + PadX, (float)(eq.X + eq.Width) - PadX - layout.Width),
            _ => (float)eq.X + MathF.Max(PadX, ((float)eq.Width - layout.Width) * 0.5f)
        };
        float baselineY = (float)eq.Y + MathF.Max(PadY + layout.Ascent, ((float)eq.Height - layout.Height) * 0.5f + layout.Ascent);

        uint col = eq.ColorArgb == 0 ? 0xFF1E293Bu : eq.ColorArgb;
        DrawFormattedFormula(canvas, ast, layout, drawX, baselineY, fs, new SKColor(col), style, eq.HighlightArgb, eq.Underline, eq.Strikethrough);
        if (rotated) canvas.Restore();
    }

    public static void RenderPreview(
        SKCanvas canvas,
        string latex,
        float width,
        float height,
        float fontSize,
        SKColor color,
        string? fontFamily = null,
        bool bold = false,
        bool forceItalic = false,
        bool underline = false,
        bool strikethrough = false,
        uint highlightArgb = 0)
    {
        var style = new MathRenderStyle(string.IsNullOrWhiteSpace(fontFamily) ? "Cambria Math" : fontFamily.Trim(), bold, forceItalic);
        var ast = Parse(string.IsNullOrWhiteSpace(latex) ? @"\text{Type an equation...}" : latex);
        var layout = MeasureNode(ast, fontSize, style);
        float scale = 1f;
        if (layout.Width > width - 20f && layout.Width > 1f)
            scale = Math.Min(scale, (width - 20f) / layout.Width);
        if (layout.Height > height - 16f && layout.Height > 1f)
            scale = Math.Min(scale, (height - 16f) / layout.Height);

        canvas.Save();
        float cx = width * 0.5f;
        float cy = height * 0.5f;
        canvas.Translate(cx, cy);
        canvas.Scale(scale, scale);
        float startX = -layout.Width * 0.5f;
        float baselineY = (layout.Ascent - layout.Descent) * 0.5f;
        DrawFormattedFormula(canvas, ast, layout, startX, baselineY, fontSize, color, style, highlightArgb, underline, strikethrough);
        canvas.Restore();
    }

    private static void DrawFormattedFormula(
        SKCanvas canvas,
        MathNode ast,
        LayoutBox layout,
        float drawX,
        float baselineY,
        float fs,
        SKColor color,
        MathRenderStyle style,
        uint highlightArgb,
        bool underline,
        bool strikethrough)
    {
        if ((highlightArgb >> 24) > 0 && layout.Width > 0.5f)
        {
            using var hlPaint = new SKPaint
            {
                Color = new SKColor(highlightArgb),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            var hlRect = new SKRect(
                drawX - 2f,
                baselineY - layout.Ascent - 1f,
                drawX + layout.Width + 2f,
                baselineY + layout.Descent + 1f);
            canvas.DrawRoundRect(hlRect, 3f, 3f, hlPaint);
        }

        DrawNode(canvas, ast, drawX, baselineY, fs, color, style);

        if ((underline || strikethrough) && layout.Width > 0.5f)
        {
            float decoStroke = MathF.Max(1.1f, fs * (style.Bold ? 0.08f : 0.06f));
            using var decoPaint = new SKPaint
            {
                Color = color,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = decoStroke,
                StrokeCap = SKStrokeCap.Round,
                IsAntialias = true
            };
            if (underline)
            {
                float ulY = baselineY + MathF.Max(2f, layout.Descent * 0.65f);
                canvas.DrawLine(drawX, ulY, drawX + layout.Width, ulY, decoPaint);
            }
            if (strikethrough)
            {
                float stY = baselineY - (fs * 0.28f);
                canvas.DrawLine(drawX, stY, drawX + layout.Width, stY, decoPaint);
            }
        }
    }

    // ==================== PARSER ====================

    private static MathNode Parse(string input)
    {
        int pos = 0;
        return ParseSequence(input, ref pos, stopChar: null, stopToken: null);
    }

    private static RowNode ParseSequence(string s, ref int pos, char? stopChar, string? stopToken)
    {
        var items = new List<MathNode>();
        while (pos < s.Length)
        {
            if (stopChar.HasValue && s[pos] == stopChar.Value)
            {
                pos++;
                break;
            }
            if (stopToken != null && s.AsSpan(pos).StartsWith(stopToken, StringComparison.Ordinal))
            {
                break;
            }
            if (char.IsWhiteSpace(s[pos]))
            {
                pos++;
                continue;
            }

            var atom = ParseAtom(s, ref pos);
            if (atom == null) continue;

            // Attach optional _sub and ^sup in any order
            MathNode? sub = null;
            MathNode? sup = null;
            while (pos < s.Length)
            {
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == '_' && sub == null)
                {
                    pos++;
                    SkipWs(s, ref pos);
                    sub = ParseScriptArg(s, ref pos);
                }
                else if (pos < s.Length && s[pos] == '^' && sup == null)
                {
                    pos++;
                    SkipWs(s, ref pos);
                    sup = ParseScriptArg(s, ref pos);
                }
                else
                {
                    break;
                }
            }

            if (sub != null || sup != null)
            {
                items.Add(new ScriptNode(atom, sub, sup));
            }
            else
            {
                items.Add(atom);
            }
        }
        return new RowNode(items);
    }

    private static MathNode? ParseAtom(string s, ref int pos)
    {
        SkipWs(s, ref pos);
        if (pos >= s.Length) return null;

        char c = s[pos];
        if (c == '{')
        {
            pos++;
            return ParseSequence(s, ref pos, stopChar: '}', stopToken: null);
        }

        if (c == '\\')
        {
            return ParseCommand(s, ref pos);
        }

        // Single character token
        pos++;
        if (c == '-') return new TextNodeMath(" − ", Italic: false);
        if (c is '+' or '=' or '<' or '>') return new TextNodeMath($" {c} ", Italic: false);
        if (c == ',') return new TextNodeMath(", ", Italic: false);
        bool isLetter = char.IsLetter(c);
        return new TextNodeMath(c.ToString(), Italic: isLetter);
    }

    private static MathNode ParseScriptArg(string s, ref int pos)
    {
        SkipWs(s, ref pos);
        if (pos >= s.Length) return new TextNodeMath(string.Empty, false);
        if (s[pos] == '{')
        {
            pos++;
            return ParseSequence(s, ref pos, stopChar: '}', stopToken: null);
        }
        return ParseAtom(s, ref pos) ?? new TextNodeMath(string.Empty, false);
    }

    private static MathNode ParseCommand(string s, ref int pos)
    {
        pos++; // skip '\'
        if (pos >= s.Length) return new TextNodeMath("\\", false);

        if (!char.IsLetter(s[pos]))
        {
            char esc = s[pos++];
            return esc switch
            {
                ',' or ';' or ':' or ' ' => new TextNodeMath(" ", false),
                '{' or '}' or '%' or '$' or '#' or '_' => new TextNodeMath(esc.ToString(), false),
                '\\' => new TextNodeMath(" ", false),
                _ => new TextNodeMath(esc.ToString(), false)
            };
        }

        int start = pos;
        while (pos < s.Length && char.IsLetter(s[pos])) pos++;
        string cmd = s[start..pos];

        if (cmd is "left" or "right")
        {
            SkipWs(s, ref pos);
            if (pos < s.Length)
            {
                char delim = s[pos++];
                if (delim == '.') return new TextNodeMath(string.Empty, false);
                if (delim == '\\' && pos < s.Length) delim = s[pos++];
                return new TextNodeMath(delim.ToString(), false);
            }
            return new TextNodeMath(string.Empty, false);
        }

        if (cmd is "frac" or "dfrac" or "tfrac")
        {
            var num = ParseScriptArg(s, ref pos);
            var den = ParseScriptArg(s, ref pos);
            return new FracNode(num, den);
        }

        if (cmd == "sqrt")
        {
            SkipWs(s, ref pos);
            MathNode? index = null;
            if (pos < s.Length && s[pos] == '[')
            {
                pos++;
                index = ParseSequence(s, ref pos, stopChar: ']', stopToken: null);
            }
            var body = ParseScriptArg(s, ref pos);
            return new SqrtNode(body, index);
        }

        if (cmd is "vec" or "hat" or "bar" or "overline")
        {
            var body = ParseScriptArg(s, ref pos);
            return new AccentNode(body, cmd);
        }

        if (cmd is "text" or "mathrm" or "operatorname")
        {
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == '{')
            {
                pos++;
                int depth = 1;
                var sb = new StringBuilder();
                while (pos < s.Length && depth > 0)
                {
                    if (s[pos] == '{') depth++;
                    else if (s[pos] == '}') { depth--; if (depth == 0) { pos++; break; } }
                    sb.Append(s[pos++]);
                }
                return new TextNodeMath(sb.ToString(), Italic: false);
            }
        }

        if (cmd == "mathbb")
        {
            SkipWs(s, ref pos);
            var arg = ParseScriptArg(s, ref pos);
            string ch = arg is TextNodeMath t ? t.Text.Trim() : (arg is RowNode r && r.Children.FirstOrDefault() is TextNodeMath rt ? rt.Text.Trim() : "");
            if (Symbols.TryGetValue("mathbb" + ch, out var bb))
            {
                return new TextNodeMath(bb, false);
            }
            return arg;
        }

        if (cmd == "begin")
        {
            string env = ReadBraceText(s, ref pos);
            string endTag = $@"\end{{{env}}}";
            int endIdx = s.IndexOf(endTag, pos, StringComparison.Ordinal);
            string inner = endIdx >= 0 ? s[pos..endIdx] : s[pos..];
            pos = endIdx >= 0 ? endIdx + endTag.Length : s.Length;

            var rowStrings = inner.Split(@"\\", StringSplitOptions.None);
            var matrixRows = new List<List<MathNode>>();
            foreach (var rs in rowStrings)
            {
                var cols = rs.Split('&');
                var parsedCols = new List<MathNode>();
                foreach (var col in cols)
                {
                    int cpos = 0;
                    parsedCols.Add(ParseSequence(col.Trim(), ref cpos, null, null));
                }
                matrixRows.Add(parsedCols);
            }

            (string ld, string rd) = env switch
            {
                "pmatrix" => ("(", ")"),
                "bmatrix" => ("[", "]"),
                "Bmatrix" => ("{", "}"),
                "vmatrix" => ("|", "|"),
                "cases" => ("{", ""),
                _ => ("", "")
            };
            return new MatrixNode(matrixRows, ld, rd);
        }

        if (cmd is "quad" or "qquad")
        {
            return new TextNodeMath(cmd == "qquad" ? "    " : "  ", false);
        }

        if (BigOperators.Contains(cmd))
        {
            string glyph = Symbols.TryGetValue(cmd, out var sym) ? sym : cmd;
            return new TextNodeMath(glyph, Italic: false, IsBigOp: true);
        }

        if (UprightFunctions.Contains(cmd))
        {
            return new TextNodeMath(cmd, Italic: false);
        }

        if (Symbols.TryGetValue(cmd, out var mapped))
        {
            bool padOp = cmd is "pm" or "mp" or "times" or "cdot" or "div" or "le" or "leq" or "ge" or "geq"
                or "neq" or "ne" or "approx" or "equiv" or "to" or "rightarrow" or "leftarrow" or "leftrightarrow"
                or "Rightarrow" or "Leftarrow" or "Leftrightarrow" or "in" or "notin" or "subset" or "cup" or "cap";
            return new TextNodeMath(padOp ? $" {mapped} " : mapped, Italic: false);
        }

        return new TextNodeMath(cmd, Italic: false);
    }

    private static string ReadBraceText(string s, ref int pos)
    {
        SkipWs(s, ref pos);
        if (pos >= s.Length || s[pos] != '{') return string.Empty;
        pos++;
        int start = pos;
        while (pos < s.Length && s[pos] != '}') pos++;
        string result = s[start..pos].Trim();
        if (pos < s.Length && s[pos] == '}') pos++;
        return result;
    }

    private static void SkipWs(string s, ref int pos)
    {
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
    }

    // ==================== MEASURE & DRAW ====================

    private static SKTypeface ResolveTypeface(MathRenderStyle style, bool italic, string? text = null)
    {
        bool useItalic = style.ForceItalic || italic;
        string family = string.IsNullOrWhiteSpace(style.FontFamily) ? "Cambria Math" : style.FontFamily;
        bool isDefaultMath = string.Equals(family, "Cambria Math", StringComparison.OrdinalIgnoreCase);

        SKTypeface candidate;
        if (isDefaultMath)
        {
            candidate = (style.Bold, useItalic) switch
            {
                (true, true) => BoldItalicMathFont,
                (true, false) => BoldMathFont,
                (false, true) => ItalicMathFont,
                _ => RegularMathFont
            };
        }
        else
        {
            candidate = CustomTypefaceCache.GetOrAdd((family, style.Bold, useItalic), key =>
            {
                var weight = key.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
                var slant = key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;
                var fs = new SKFontStyle(weight, SKFontStyleWidth.Normal, slant);
                return SKTypeface.FromFamilyName(key.Family, fs)
                    ?? (key.Bold ? BoldMathFont : RegularMathFont);
            });
        }

        // Fall back cleanly to RegularMathFont when a custom/styled typeface lacks a math symbol glyph (e.g. ∑, ∫, ℝ)
        if (!string.IsNullOrEmpty(text) && !ReferenceEquals(candidate, RegularMathFont) && !candidate.ContainsGlyphs(text))
        {
            return RegularMathFont;
        }
        return candidate;
    }

    private static SKFont CreateFont(float size, bool italic, MathRenderStyle style, string? text = null)
        => new(ResolveTypeface(style, italic, text), size);

    private static LayoutBox MeasureNode(MathNode node, float fs, MathRenderStyle style)
    {
        switch (node)
        {
            case RowNode row:
            {
                float w = 0f, asc = fs * 0.72f, desc = fs * 0.22f;
                for (int i = 0; i < row.Children.Count; i++)
                {
                    var b = MeasureNode(row.Children[i], fs, style);
                    w += b.Width;
                    if (b.Ascent > asc) asc = b.Ascent;
                    if (b.Descent > desc) desc = b.Descent;
                }
                return new LayoutBox(w, asc, desc);
            }
            case TextNodeMath t:
            {
                float effFs = t.IsBigOp ? fs * 1.45f : fs;
                using var font = CreateFont(effFs, t.Italic, style, t.Text);
                font.GetFontMetrics(out var m);
                float w = font.MeasureText(t.Text);
                return new LayoutBox(w, -m.Ascent, m.Descent);
            }
            case FracNode f:
            {
                float childFs = MathF.Max(8f, fs * 0.80f);
                var numB = MeasureNode(f.Num, childFs, style);
                var denB = MeasureNode(f.Den, childFs, style);
                float w = MathF.Max(numB.Width, denB.Width) + (fs * 0.35f);
                float axis = fs * 0.28f;
                float gap = fs * 0.14f;
                float asc = axis + gap + numB.Height;
                float desc = MathF.Max(fs * 0.22f, gap + denB.Height - axis);
                return new LayoutBox(w, asc, desc);
            }
            case SqrtNode sq:
            {
                var bodyB = MeasureNode(sq.Body, fs, style);
                float radicalW = fs * 0.65f;
                float idxW = 0f;
                if (sq.Index != null)
                {
                    idxW = MeasureNode(sq.Index, MathF.Max(7f, fs * 0.58f), style).Width * 0.7f;
                }
                return new LayoutBox(idxW + radicalW + bodyB.Width + (fs * 0.15f), bodyB.Ascent + (fs * 0.22f), bodyB.Descent + 1.5f);
            }
            case ScriptNode sc:
            {
                var baseB = MeasureNode(sc.Base, fs, style);
                float sFs = MathF.Max(7.5f, fs * 0.66f);
                var subB = sc.Sub != null ? MeasureNode(sc.Sub, sFs, style) : default;
                var supB = sc.Sup != null ? MeasureNode(sc.Sup, sFs, style) : default;

                if (sc.Base is TextNodeMath { IsBigOp: true })
                {
                    float w = MathF.Max(baseB.Width, MathF.Max(subB.Width, supB.Width)) + (fs * 0.18f);
                    float asc = baseB.Ascent + (sc.Sup != null ? supB.Height + 2f : 0f);
                    float desc = baseB.Descent + (sc.Sub != null ? subB.Height + 2f : 0f);
                    return new LayoutBox(w, asc, desc);
                }

                float scriptW = MathF.Max(subB.Width, supB.Width);
                float asc2 = sc.Sup != null ? MathF.Max(baseB.Ascent, (fs * 0.42f) + supB.Ascent) : baseB.Ascent;
                float desc2 = sc.Sub != null ? MathF.Max(baseB.Descent, (fs * 0.25f) + subB.Descent) : baseB.Descent;
                return new LayoutBox(baseB.Width + scriptW + 1.5f, asc2, desc2);
            }
            case AccentNode acc:
            {
                var bodyB = MeasureNode(acc.Body, fs, style);
                return new LayoutBox(bodyB.Width + 2f, bodyB.Ascent + (fs * 0.28f), bodyB.Descent);
            }
            case MatrixNode mat:
            {
                int rowCount = mat.Rows.Count;
                int colCount = rowCount > 0 ? mat.Rows.Max(r => r.Count) : 0;
                float[] colW = new float[colCount];
                float totalH = 0f;
                float colGap = fs * 0.65f;
                float rowGap = fs * 0.30f;

                for (int r = 0; r < rowCount; r++)
                {
                    float rowH = fs;
                    for (int c = 0; c < mat.Rows[r].Count; c++)
                    {
                        var cb = MeasureNode(mat.Rows[r][c], fs * 0.9f, style);
                        if (cb.Width > colW[c]) colW[c] = cb.Width;
                        if (cb.Height > rowH) rowH = cb.Height;
                    }
                    totalH += rowH + (r < rowCount - 1 ? rowGap : 0f);
                }

                float delimW = (!string.IsNullOrEmpty(mat.LeftDelim) ? fs * 0.45f : 0f) +
                               (!string.IsNullOrEmpty(mat.RightDelim) ? fs * 0.45f : 0f);
                float innerW = colW.Sum() + Math.Max(0, colCount - 1) * colGap;
                float halfH = totalH * 0.5f;
                float axis = fs * 0.28f;
                return new LayoutBox(innerW + delimW + (fs * 0.3f), halfH + axis, MathF.Max(fs * 0.25f, halfH - axis));
            }
            default:
                return new LayoutBox(0, fs * 0.7f, fs * 0.2f);
        }
    }

    private static void DrawNode(SKCanvas canvas, MathNode node, float x, float baselineY, float fs, SKColor color, MathRenderStyle style)
    {
        float boldStrokeMul = style.Bold ? 1.35f : 1.0f;
        switch (node)
        {
            case RowNode row:
            {
                float cx = x;
                for (int i = 0; i < row.Children.Count; i++)
                {
                    var child = row.Children[i];
                    var b = MeasureNode(child, fs, style);
                    DrawNode(canvas, child, cx, baselineY, fs, color, style);
                    cx += b.Width;
                }
                break;
            }
            case TextNodeMath t:
            {
                float effFs = t.IsBigOp ? fs * 1.45f : fs;
                using var font = CreateFont(effFs, t.Italic, style, t.Text);
                using var paint = new SKPaint { Color = color, IsAntialias = true };
                float shiftY = t.IsBigOp ? fs * 0.12f : 0f;
                canvas.DrawText(t.Text, x, baselineY + shiftY, SKTextAlign.Left, font, paint);
                break;
            }
            case FracNode f:
            {
                float childFs = MathF.Max(8f, fs * 0.80f);
                var box = MeasureNode(f, fs, style);
                var numB = MeasureNode(f.Num, childFs, style);
                var denB = MeasureNode(f.Den, childFs, style);
                float barY = baselineY - (fs * 0.28f);
                float gap = fs * 0.14f;

                DrawNode(canvas, f.Num, x + (box.Width - numB.Width) * 0.5f, barY - gap - numB.Descent, childFs, color, style);
                DrawNode(canvas, f.Den, x + (box.Width - denB.Width) * 0.5f, barY + gap + denB.Ascent, childFs, color, style);

                using var linePaint = new SKPaint
                {
                    Color = color,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = MathF.Max(1.1f, fs * 0.06f) * boldStrokeMul,
                    IsAntialias = true
                };
                canvas.DrawLine(x + 2f, barY, x + box.Width - 2f, barY, linePaint);
                break;
            }
            case SqrtNode sq:
            {
                var bodyB = MeasureNode(sq.Body, fs, style);
                float idxW = 0f;
                if (sq.Index != null)
                {
                    float idxFs = MathF.Max(7f, fs * 0.58f);
                    var idxB = MeasureNode(sq.Index, idxFs, style);
                    idxW = idxB.Width * 0.7f;
                    DrawNode(canvas, sq.Index, x, baselineY - (bodyB.Ascent * 0.55f), idxFs, color, style);
                }

                float radX = x + idxW;
                float radicalW = fs * 0.65f;
                float topY = baselineY - bodyB.Ascent - (fs * 0.14f);
                float botY = baselineY + bodyB.Descent;

                using var path = new SKPath();
                path.MoveTo(radX, baselineY - (fs * 0.18f));
                path.LineTo(radX + radicalW * 0.28f, baselineY - (fs * 0.24f));
                path.LineTo(radX + radicalW * 0.54f, botY);
                path.LineTo(radX + radicalW, topY);
                path.LineTo(radX + radicalW + bodyB.Width + (fs * 0.10f), topY);

                using var strokePaint = new SKPaint
                {
                    Color = color,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = MathF.Max(1.1f, fs * 0.06f) * boldStrokeMul,
                    StrokeJoin = SKStrokeJoin.Miter,
                    IsAntialias = true
                };
                canvas.DrawPath(path, strokePaint);
                DrawNode(canvas, sq.Body, radX + radicalW + 1f, baselineY, fs, color, style);
                break;
            }
            case ScriptNode sc:
            {
                var baseB = MeasureNode(sc.Base, fs, style);
                float sFs = MathF.Max(7.5f, fs * 0.66f);

                if (sc.Base is TextNodeMath { IsBigOp: true })
                {
                    var totalB = MeasureNode(sc, fs, style);
                    DrawNode(canvas, sc.Base, x + (totalB.Width - baseB.Width) * 0.5f, baselineY, fs, color, style);
                    if (sc.Sup != null)
                    {
                        var supB = MeasureNode(sc.Sup, sFs, style);
                        DrawNode(canvas, sc.Sup, x + (totalB.Width - supB.Width) * 0.5f, baselineY - baseB.Ascent - supB.Descent - 1f, sFs, color, style);
                    }
                    if (sc.Sub != null)
                    {
                        var subB = MeasureNode(sc.Sub, sFs, style);
                        DrawNode(canvas, sc.Sub, x + (totalB.Width - subB.Width) * 0.5f, baselineY + baseB.Descent + subB.Ascent + 1f, sFs, color, style);
                    }
                    break;
                }

                DrawNode(canvas, sc.Base, x, baselineY, fs, color, style);
                if (sc.Sup != null)
                {
                    DrawNode(canvas, sc.Sup, x + baseB.Width + 1f, baselineY - (fs * 0.42f), sFs, color, style);
                }
                if (sc.Sub != null)
                {
                    DrawNode(canvas, sc.Sub, x + baseB.Width + 1f, baselineY + (fs * 0.25f), sFs, color, style);
                }
                break;
            }
            case AccentNode acc:
            {
                var bodyB = MeasureNode(acc.Body, fs, style);
                DrawNode(canvas, acc.Body, x + 1f, baselineY, fs, color, style);
                float accentY = baselineY - bodyB.Ascent - (fs * 0.14f);
                using var p = new SKPaint
                {
                    Color = color,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = MathF.Max(1.0f, fs * 0.055f) * boldStrokeMul,
                    StrokeCap = SKStrokeCap.Round,
                    IsAntialias = true
                };
                if (acc.Kind == "vec")
                {
                    canvas.DrawLine(x + 1f, accentY, x + bodyB.Width, accentY, p);
                    canvas.DrawLine(x + bodyB.Width - 3.5f, accentY - 2.5f, x + bodyB.Width, accentY, p);
                    canvas.DrawLine(x + bodyB.Width - 3.5f, accentY + 2.5f, x + bodyB.Width, accentY, p);
                }
                else if (acc.Kind == "hat")
                {
                    float mx = x + 1f + bodyB.Width * 0.5f;
                    canvas.DrawLine(mx - 4f, accentY + 2f, mx, accentY - 2.5f, p);
                    canvas.DrawLine(mx, accentY - 2.5f, mx + 4f, accentY + 2f, p);
                }
                else
                {
                    canvas.DrawLine(x + 1f, accentY, x + bodyB.Width + 1f, accentY, p);
                }
                break;
            }
            case MatrixNode mat:
            {
                int rowCount = mat.Rows.Count;
                int colCount = rowCount > 0 ? mat.Rows.Max(r => r.Count) : 0;
                float cellFs = fs * 0.9f;
                float[] colW = new float[colCount];
                float[] rowAsc = new float[rowCount];
                float[] rowDesc = new float[rowCount];
                float colGap = fs * 0.65f;
                float rowGap = fs * 0.30f;
                float totalH = 0f;

                for (int r = 0; r < rowCount; r++)
                {
                    rowAsc[r] = cellFs * 0.7f;
                    rowDesc[r] = cellFs * 0.25f;
                    for (int c = 0; c < mat.Rows[r].Count; c++)
                    {
                        var cb = MeasureNode(mat.Rows[r][c], cellFs, style);
                        if (cb.Width > colW[c]) colW[c] = cb.Width;
                        if (cb.Ascent > rowAsc[r]) rowAsc[r] = cb.Ascent;
                        if (cb.Descent > rowDesc[r]) rowDesc[r] = cb.Descent;
                    }
                    totalH += rowAsc[r] + rowDesc[r] + (r < rowCount - 1 ? rowGap : 0f);
                }

                float topY = baselineY - (fs * 0.28f) - (totalH * 0.5f);
                float botY = topY + totalH;
                float leftPad = !string.IsNullOrEmpty(mat.LeftDelim) ? fs * 0.45f : 0f;
                float innerW = colW.Sum() + Math.Max(0, colCount - 1) * colGap;

                DrawMatrixDelimiter(canvas, mat.LeftDelim, x + 2f, topY, botY, fs, color, boldStrokeMul, isLeft: true);
                DrawMatrixDelimiter(canvas, mat.RightDelim, x + leftPad + innerW + (fs * 0.22f), topY, botY, fs, color, boldStrokeMul, isLeft: false);

                float cy = topY;
                for (int r = 0; r < rowCount; r++)
                {
                    float rowBaseline = cy + rowAsc[r];
                    float cx = x + leftPad + (fs * 0.12f);
                    for (int c = 0; c < mat.Rows[r].Count; c++)
                    {
                        var cb = MeasureNode(mat.Rows[r][c], cellFs, style);
                        DrawNode(canvas, mat.Rows[r][c], cx + (colW[c] - cb.Width) * 0.5f, rowBaseline, cellFs, color, style);
                        cx += colW[c] + colGap;
                    }
                    cy += rowAsc[r] + rowDesc[r] + rowGap;
                }
                break;
            }
        }
    }

    private static void DrawMatrixDelimiter(SKCanvas canvas, string delim, float x, float topY, float botY, float fs, SKColor color, float boldStrokeMul, bool isLeft)
    {
        if (string.IsNullOrEmpty(delim)) return;
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = MathF.Max(1.2f, fs * 0.065f) * boldStrokeMul,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };
        float midY = (topY + botY) * 0.5f;
        float w = fs * 0.28f;

        if (delim is "(" or ")")
        {
            using var path = new SKPath();
            if (isLeft)
            {
                path.MoveTo(x + w, topY);
                path.QuadTo(x - w * 0.4f, midY, x + w, botY);
            }
            else
            {
                path.MoveTo(x, topY);
                path.QuadTo(x + w * 1.4f, midY, x, botY);
            }
            canvas.DrawPath(path, paint);
        }
        else if (delim is "[" or "]")
        {
            using var path = new SKPath();
            if (isLeft)
            {
                path.MoveTo(x + w, topY);
                path.LineTo(x, topY);
                path.LineTo(x, botY);
                path.LineTo(x + w, botY);
            }
            else
            {
                path.MoveTo(x, topY);
                path.LineTo(x + w, topY);
                path.LineTo(x + w, botY);
                path.LineTo(x, botY);
            }
            canvas.DrawPath(path, paint);
        }
        else if (delim == "|")
        {
            canvas.DrawLine(x + w * 0.5f, topY, x + w * 0.5f, botY, paint);
        }
        else if (delim is "{" or "}")
        {
            using var path = new SKPath();
            float dir = isLeft ? 1f : -1f;
            float bx = isLeft ? x + w * 0.5f : x + w * 0.5f;
            path.MoveTo(bx + dir * w * 0.5f, topY);
            path.QuadTo(bx, topY, bx, midY - 4f);
            path.LineTo(bx - dir * w * 0.45f, midY);
            path.LineTo(bx, midY + 4f);
            path.QuadTo(bx, botY, bx + dir * w * 0.5f, botY);
            canvas.DrawPath(path, paint);
        }
    }
}
