using BetterNotes.Core.Models;

namespace BetterNotes.Core.History;

public interface IUndoableAction
{
    string Description { get; }
    void Execute();
    void Undo();
}

public sealed class UndoRedoManager
{
    private readonly Stack<IUndoableAction> _undoStack = new();
    private readonly Stack<IUndoableAction> _redoStack = new();

    public event Action? StateChanged;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void Execute(IUndoableAction action)
    {
        action.Execute();
        _undoStack.Push(action);
        _redoStack.Clear();
        StateChanged?.Invoke();
    }

    public void RecordAlreadyExecuted(IUndoableAction action)
    {
        _undoStack.Push(action);
        _redoStack.Clear();
        StateChanged?.Invoke();
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0)
        {
            return false;
        }

        var action = _undoStack.Pop();
        action.Undo();
        _redoStack.Push(action);
        StateChanged?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0)
        {
            return false;
        }

        var action = _redoStack.Pop();
        action.Execute();
        _undoStack.Push(action);
        StateChanged?.Invoke();
        return true;
    }

    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        StateChanged?.Invoke();
    }
}

public sealed class AddStrokeAction(PageDocument document, InkStroke stroke) : IUndoableAction
{
    public string Description => "Draw stroke";

    public void Execute()
    {
        if (!document.Strokes.Contains(stroke))
        {
            document.Strokes.Add(stroke);
        }
    }

    public void Undo()
    {
        document.Strokes.Remove(stroke);
    }
}

public sealed class ReplaceStrokeAction(
    PageDocument document,
    InkStroke originalStroke,
    InkStroke replacementStroke,
    string description = "Snap to shape") : IUndoableAction
{
    public string Description => description;

    public void Execute()
    {
        int idx = document.Strokes.IndexOf(originalStroke);
        if (idx >= 0)
        {
            document.Strokes[idx] = replacementStroke;
        }
        else if (!document.Strokes.Contains(replacementStroke))
        {
            document.Strokes.Add(replacementStroke);
        }
    }

    public void Undo()
    {
        int idx = document.Strokes.IndexOf(replacementStroke);
        if (idx >= 0)
        {
            document.Strokes[idx] = originalStroke;
        }
        else if (!document.Strokes.Contains(originalStroke))
        {
            document.Strokes.Add(originalStroke);
        }
    }
}

public sealed class RemoveStrokesAction(PageDocument document, IReadOnlyList<InkStroke> removedStrokes) : IUndoableAction
{
    private readonly List<InkStroke> _strokes = [.. removedStrokes];

    public string Description => "Erase strokes";

    public void Execute()
    {
        foreach (var s in _strokes)
        {
            document.Strokes.Remove(s);
        }
    }

    public void Undo()
    {
        foreach (var s in _strokes)
        {
            if (!document.Strokes.Contains(s))
            {
                document.Strokes.Add(s);
            }
        }
    }
}

public sealed class ReplaceStrokesAction(
    PageDocument document,
    IReadOnlyList<InkStroke> removedStrokes,
    IReadOnlyList<InkStroke> addedStrokes) : IUndoableAction
{
    private readonly List<InkStroke> _removed = [.. removedStrokes];
    private readonly List<InkStroke> _added = [.. addedStrokes];

    public string Description => "Point erase";

    public void Execute()
    {
        foreach (var s in _removed)
        {
            document.Strokes.Remove(s);
        }
        foreach (var s in _added)
        {
            if (!document.Strokes.Contains(s))
            {
                document.Strokes.Add(s);
            }
        }
    }

    public void Undo()
    {
        foreach (var s in _added)
        {
            document.Strokes.Remove(s);
        }
        foreach (var s in _removed)
        {
            if (!document.Strokes.Contains(s))
            {
                document.Strokes.Add(s);
            }
        }
    }
}

public sealed class AddPdfPlacementAction(
    PageDocument document,
    PdfPlacement placement,
    Action? onExecuted = null,
    Action? onUndone = null) : IUndoableAction
{
    public string Description => $"Insert PDF {placement.DisplayName}";

    public void Execute()
    {
        if (!document.PdfPlacements.Contains(placement))
        {
            document.PdfPlacements.Add(placement);
        }
        onExecuted?.Invoke();
    }

    public void Undo()
    {
        document.PdfPlacements.Remove(placement);
        onUndone?.Invoke();
    }
}

public sealed class RemovePdfPlacementsAction(
    PageDocument document,
    IReadOnlyList<(PdfPlacement Placement, int Index)> removed) : IUndoableAction
{
    private readonly List<(PdfPlacement Placement, int Index)> _removed = [.. removed];

    public string Description => _removed.Count == 1
        ? $"Remove PDF {_removed[0].Placement.DisplayName}"
        : $"Remove {_removed.Count} PDFs";

    public void Execute()
    {
        foreach (var (placement, _) in _removed)
        {
            document.PdfPlacements.Remove(placement);
        }
    }

    public void Undo()
    {
        foreach (var (placement, index) in _removed.OrderBy(r => r.Index))
        {
            if (document.PdfPlacements.Contains(placement)) continue;
            if (index >= 0 && index <= document.PdfPlacements.Count)
            {
                document.PdfPlacements.Insert(index, placement);
            }
            else
            {
                document.PdfPlacements.Add(placement);
            }
        }
    }
}

public sealed class AddTextNoteAction(PageDocument document, TextNote note) : IUndoableAction
{
    public string Description => "Add text note";

    public void Execute()
    {
        if (!document.TextNotes.Contains(note))
        {
            document.TextNotes.Add(note);
        }
    }

    public void Undo()
    {
        document.TextNotes.Remove(note);
    }
}

public sealed class RemoveTextNoteAction(PageDocument document, TextNote note) : IUndoableAction
{
    public string Description => "Delete text note";

    public void Execute()
    {
        document.TextNotes.Remove(note);
    }

    public void Undo()
    {
        if (!document.TextNotes.Contains(note))
        {
            document.TextNotes.Add(note);
        }
    }
}

public sealed class MoveSelectionAction(
    IReadOnlyList<InkStroke> strokes,
    IReadOnlyList<TextNote> textNotes,
    double deltaX,
    double deltaY,
    IReadOnlyList<ImagePlacement>? images = null,
    IReadOnlyList<EquationNote>? equations = null,
    IReadOnlyList<CanvasLink>? links = null) : IUndoableAction
{
    private readonly List<InkStroke> _strokes = [.. strokes];
    private readonly List<TextNote> _notes = [.. textNotes];
    private readonly List<ImagePlacement> _images = images != null ? [.. images] : [];
    private readonly List<EquationNote> _equations = equations != null ? [.. equations] : [];
    private readonly List<CanvasLink> _links = links != null ? [.. links] : [];

    public string Description => "Move selection";

    public void Execute() => Shift(deltaX, deltaY);
    public void Undo() => Shift(-deltaX, -deltaY);

    private void Shift(double dx, double dy)
    {
        foreach (var s in _strokes)
        {
            for (int i = 0; i < s.Points.Count; i++)
            {
                var p = s.Points[i];
                s.Points[i] = new InkPoint(p.X + dx, p.Y + dy, p.Pressure);
            }
            if (s.SubPaths != null)
            {
                for (int k = 0; k < s.SubPaths.Count; k++)
                {
                    var sp = s.SubPaths[k];
                    for (int i = 0; i < sp.Count; i++)
                    {
                        var p = sp[i];
                        sp[i] = new InkPoint(p.X + dx, p.Y + dy, p.Pressure);
                    }
                }
            }
            s.RecalculateBounds();
        }
        foreach (var n in _notes)
        {
            n.X += dx;
            n.Y += dy;
        }
        foreach (var img in _images)
        {
            img.X += dx;
            img.Y += dy;
        }
        foreach (var eq in _equations)
        {
            eq.X += dx;
            eq.Y += dy;
        }
        foreach (var lnk in _links)
        {
            lnk.X += dx;
            lnk.Y += dy;
        }
    }
}

public sealed class DeleteSelectionAction(
    PageDocument document,
    IReadOnlyList<InkStroke> strokes,
    IReadOnlyList<TextNote> textNotes,
    IReadOnlyList<ImagePlacement>? images = null,
    IReadOnlyList<EquationNote>? equations = null,
    IReadOnlyList<CanvasLink>? links = null) : IUndoableAction
{
    private readonly List<InkStroke> _strokes = [.. strokes];
    private readonly List<TextNote> _notes = [.. textNotes];
    private readonly List<ImagePlacement> _images = images != null ? [.. images] : [];
    private readonly List<EquationNote> _equations = equations != null ? [.. equations] : [];
    private readonly List<CanvasLink> _links = links != null ? [.. links] : [];

    public string Description => "Delete selection";

    public void Execute()
    {
        foreach (var s in _strokes) document.Strokes.Remove(s);
        foreach (var n in _notes) document.TextNotes.Remove(n);
        foreach (var img in _images) document.Images.Remove(img);
        foreach (var eq in _equations) document.Equations.Remove(eq);
        foreach (var lnk in _links) document.Links.Remove(lnk);
    }

    public void Undo()
    {
        foreach (var s in _strokes)
        {
            if (!document.Strokes.Contains(s)) document.Strokes.Add(s);
        }
        foreach (var n in _notes)
        {
            if (!document.TextNotes.Contains(n)) document.TextNotes.Add(n);
        }
        foreach (var img in _images)
        {
            if (!document.Images.Contains(img)) document.Images.Add(img);
        }
        foreach (var eq in _equations)
        {
            if (!document.Equations.Contains(eq)) document.Equations.Add(eq);
        }
        foreach (var lnk in _links)
        {
            if (!document.Links.Contains(lnk)) document.Links.Add(lnk);
        }
    }
}

public sealed record ImageGeometrySnapshot(ImagePlacement Image, double X, double Y, double Width, double Height, double RotationDegrees = 0);
public sealed record EquationGeometrySnapshot(EquationNote Equation, double X, double Y, double Width, double Height, double FontSize, double RotationDegrees = 0);
public sealed record LinkGeometrySnapshot(CanvasLink Link, double X, double Y, double Width, double Height, double RotationDegrees = 0);

public sealed record StrokeGeometrySnapshot(
    InkStroke Stroke,
    List<InkPoint> Points,
    double BaseWidth,
    List<List<InkPoint>>? SubPaths = null);

public sealed record TextNoteGeometrySnapshot(TextNote Note, double X, double Y, double Width, double Height, double FontSize, double RotationDegrees = 0);

public sealed class TransformSelectionAction(
    IReadOnlyList<StrokeGeometrySnapshot> beforeStrokes,
    IReadOnlyList<StrokeGeometrySnapshot> afterStrokes,
    IReadOnlyList<TextNoteGeometrySnapshot> beforeNotes,
    IReadOnlyList<TextNoteGeometrySnapshot> afterNotes,
    IReadOnlyList<ImageGeometrySnapshot>? beforeImages = null,
    IReadOnlyList<ImageGeometrySnapshot>? afterImages = null,
    IReadOnlyList<EquationGeometrySnapshot>? beforeEquations = null,
    IReadOnlyList<EquationGeometrySnapshot>? afterEquations = null,
    IReadOnlyList<LinkGeometrySnapshot>? beforeLinks = null,
    IReadOnlyList<LinkGeometrySnapshot>? afterLinks = null) : IUndoableAction
{
    public string Description => "Scale selection";

    public void Execute() => Apply(afterStrokes, afterNotes, afterImages, afterEquations, afterLinks);
    public void Undo() => Apply(beforeStrokes, beforeNotes, beforeImages, beforeEquations, beforeLinks);

    private static void Apply(
        IReadOnlyList<StrokeGeometrySnapshot> strokes,
        IReadOnlyList<TextNoteGeometrySnapshot> notes,
        IReadOnlyList<ImageGeometrySnapshot>? images,
        IReadOnlyList<EquationGeometrySnapshot>? equations,
        IReadOnlyList<LinkGeometrySnapshot>? links)
    {
        foreach (var snap in strokes)
        {
            snap.Stroke.Points = [.. snap.Points];
            snap.Stroke.BaseWidth = snap.BaseWidth;
            snap.Stroke.SubPaths = snap.SubPaths?.Select(sp => new List<InkPoint>(sp)).ToList();
            snap.Stroke.RecalculateBounds();
        }
        foreach (var snap in notes)
        {
            double ratio = snap.Note.FontSize > 0.1 ? snap.FontSize / snap.Note.FontSize : 1.0;
            snap.Note.X = snap.X;
            snap.Note.Y = snap.Y;
            snap.Note.Width = snap.Width;
            snap.Note.Height = snap.Height;
            snap.Note.FontSize = snap.FontSize;
            snap.Note.RotationDegrees = snap.RotationDegrees;
            if (Math.Abs(ratio - 1.0) > 0.001)
            {
                foreach (var p in snap.Note.Paragraphs)
                {
                    foreach (var r in p.Runs)
                    {
                        r.FontSize = Math.Clamp(r.FontSize * ratio, 6.0, 144.0);
                    }
                }
            }
        }
        if (images != null)
        {
            foreach (var snap in images)
            {
                snap.Image.X = snap.X;
                snap.Image.Y = snap.Y;
                snap.Image.Width = snap.Width;
                snap.Image.Height = snap.Height;
                snap.Image.RotationDegrees = snap.RotationDegrees;
            }
        }
        if (equations != null)
        {
            foreach (var snap in equations)
            {
                snap.Equation.X = snap.X;
                snap.Equation.Y = snap.Y;
                snap.Equation.Width = snap.Width;
                snap.Equation.Height = snap.Height;
                snap.Equation.FontSize = snap.FontSize;
                snap.Equation.RotationDegrees = snap.RotationDegrees;
            }
        }
        if (links != null)
        {
            foreach (var snap in links)
            {
                snap.Link.X = snap.X;
                snap.Link.Y = snap.Y;
                snap.Link.Width = snap.Width;
                snap.Link.Height = snap.Height;
                snap.Link.RotationDegrees = snap.RotationDegrees;
            }
        }
    }
}

public sealed class RecolorSelectionAction : IUndoableAction
{
    private readonly IReadOnlyList<(InkStroke Stroke, uint OldColor, uint NewColor)> _strokeColors;
    private readonly IReadOnlyList<(TextNote Note, uint OldColor, uint NewColor)> _noteColors;
    private readonly IReadOnlyList<(EquationNote Equation, uint OldColor, uint NewColor)> _equationColors;
    private readonly List<(RichTextRun Run, uint OldColor, uint NewColor)> _runColors = [];

    public RecolorSelectionAction(
        IReadOnlyList<(InkStroke Stroke, uint OldColor, uint NewColor)> strokeColors,
        IReadOnlyList<(TextNote Note, uint OldColor, uint NewColor)> noteColors,
        IReadOnlyList<(EquationNote Equation, uint OldColor, uint NewColor)>? equationColors = null)
    {
        _strokeColors = strokeColors;
        _noteColors = noteColors;
        _equationColors = equationColors ?? [];
        foreach (var (note, _, next) in noteColors)
        {
            foreach (var p in note.Paragraphs)
            {
                foreach (var r in p.Runs)
                {
                    _runColors.Add((r, r.ColorArgb, next));
                }
            }
        }
    }

    public string Description => "Recolor selection";

    public void Execute()
    {
        foreach (var (s, _, next) in _strokeColors) s.ColorArgb = next;
        foreach (var (n, _, next) in _noteColors) n.ColorArgb = next;
        foreach (var (r, _, next) in _runColors) r.ColorArgb = next;
        foreach (var (e, _, next) in _equationColors) e.ColorArgb = next;
    }

    public void Undo()
    {
        foreach (var (s, prev, _) in _strokeColors) s.ColorArgb = prev;
        foreach (var (n, prev, _) in _noteColors) n.ColorArgb = prev;
        foreach (var (r, prev, _) in _runColors) r.ColorArgb = prev;
        foreach (var (e, prev, _) in _equationColors) e.ColorArgb = prev;
    }
}

public sealed class RecolorShapeFillAction(
    IReadOnlyList<(InkStroke Stroke, uint OldFillArgb, uint NewFillArgb)> changes) : IUndoableAction
{
    public string Description => "Change shape fill colour";

    public void Execute()
    {
        foreach (var (s, _, next) in changes) s.FillColorArgb = next;
    }

    public void Undo()
    {
        foreach (var (s, prev, _) in changes) s.FillColorArgb = prev;
    }
}

public sealed class RestyleSelectionThicknessAction(
    IReadOnlyList<(InkStroke Stroke, double OldWidth, double NewWidth)> changes) : IUndoableAction
{
    public string Description => "Change stroke thickness";

    public void Execute()
    {
        foreach (var (s, _, next) in changes)
        {
            s.BaseWidth = next;
            s.RecalculateBounds();
        }
    }

    public void Undo()
    {
        foreach (var (s, prev, _) in changes)
        {
            s.BaseWidth = prev;
            s.RecalculateBounds();
        }
    }
}

public sealed class RestyleSelectionLineStyleAction(
    IReadOnlyList<(InkStroke Stroke, StrokeLineStyle OldStyle, StrokeLineStyle NewStyle)> changes) : IUndoableAction
{
    public string Description => "Change stroke line style";

    public void Execute()
    {
        foreach (var (s, _, next) in changes) s.LineStyle = next;
    }

    public void Undo()
    {
        foreach (var (s, prev, _) in changes) s.LineStyle = prev;
    }
}

public sealed class BeautifyStrokesAction(
    IReadOnlyList<(InkStroke Stroke, List<InkPoint> OldPoints, List<InkPoint> NewPoints)> changes) : IUndoableAction
{
    public string Description => "Beautify handwriting";

    public void Execute()
    {
        foreach (var (s, _, next) in changes)
        {
            s.Points = [.. next];
            s.RecalculateBounds();
        }
    }

    public void Undo()
    {
        foreach (var (s, prev, _) in changes)
        {
            s.Points = [.. prev];
            s.RecalculateBounds();
        }
    }
}

public sealed class ReplaceBeautifiedStrokesAction(
    PageDocument document,
    IReadOnlyList<InkStroke> removedStrokes,
    IReadOnlyList<InkStroke> addedStrokes,
    IReadOnlyList<(InkStroke Stroke, List<InkPoint> OldPoints, List<InkPoint> NewPoints)> inPlaceChanges) : IUndoableAction
{
    public string Description => "Beautify handwriting";

    public void Execute()
    {
        foreach (var s in removedStrokes)
        {
            document.Strokes.Remove(s);
        }
        foreach (var s in addedStrokes)
        {
            if (!document.Strokes.Contains(s))
            {
                document.Strokes.Add(s);
            }
        }
        foreach (var (s, _, next) in inPlaceChanges)
        {
            s.Points = [.. next];
            s.RecalculateBounds();
        }
    }

    public void Undo()
    {
        foreach (var s in addedStrokes)
        {
            document.Strokes.Remove(s);
        }
        foreach (var s in removedStrokes)
        {
            if (!document.Strokes.Contains(s))
            {
                document.Strokes.Add(s);
            }
        }
        foreach (var (s, prev, _) in inPlaceChanges)
        {
            s.Points = [.. prev];
            s.RecalculateBounds();
        }
    }
}

public sealed class RecolorTextNoteBoxAction(
    IReadOnlyList<(TextNote Note, uint OldBgArgb, uint NewBgArgb, uint OldBorderArgb, uint NewBorderArgb)> changes,
    IReadOnlyList<(EquationNote Equation, uint OldBgArgb, uint NewBgArgb, uint OldBorderArgb, uint NewBorderArgb)>? equationChanges = null) : IUndoableAction
{
    private readonly IReadOnlyList<(EquationNote Equation, uint OldBgArgb, uint NewBgArgb, uint OldBorderArgb, uint NewBorderArgb)> _equationChanges = equationChanges ?? [];

    public string Description => "Change box style";

    public void Execute()
    {
        foreach (var (n, _, nextBg, _, nextBorder) in changes)
        {
            n.BackgroundColorArgb = nextBg;
            n.BorderColorArgb = nextBorder;
        }
        foreach (var (e, _, nextBg, _, nextBorder) in _equationChanges)
        {
            e.BackgroundColorArgb = nextBg;
            e.BorderColorArgb = nextBorder;
        }
    }

    public void Undo()
    {
        foreach (var (n, prevBg, _, prevBorder, _) in changes)
        {
            n.BackgroundColorArgb = prevBg;
            n.BorderColorArgb = prevBorder;
        }
        foreach (var (e, prevBg, _, prevBorder, _) in _equationChanges)
        {
            e.BackgroundColorArgb = prevBg;
            e.BorderColorArgb = prevBorder;
        }
    }
}

public sealed class RestyleTextNoteBoxChromeAction(
    IReadOnlyList<(TextNote Note, double OldThickness, double NewThickness, double OldRadius, double NewRadius)> changes,
    IReadOnlyList<(EquationNote Equation, double OldThickness, double NewThickness, double OldRadius, double NewRadius)>? equationChanges = null) : IUndoableAction
{
    private readonly IReadOnlyList<(EquationNote Equation, double OldThickness, double NewThickness, double OldRadius, double NewRadius)> _equationChanges = equationChanges ?? [];

    public string Description => "Change box border style";

    public void Execute()
    {
        foreach (var (n, _, nextT, _, nextR) in changes)
        {
            n.BorderThickness = nextT;
            n.CornerRadius = nextR;
        }
        foreach (var (e, _, nextT, _, nextR) in _equationChanges)
        {
            e.BorderThickness = nextT;
            e.CornerRadius = nextR;
        }
    }

    public void Undo()
    {
        foreach (var (n, prevT, _, prevR, _) in changes)
        {
            n.BorderThickness = prevT;
            n.CornerRadius = prevR;
        }
        foreach (var (e, prevT, _, prevR, _) in _equationChanges)
        {
            e.BorderThickness = prevT;
            e.CornerRadius = prevR;
        }
    }
}

public sealed record EquationFormatSnapshot(
    EquationNote Equation,
    string FontFamily,
    double FontSize,
    uint ColorArgb,
    uint HighlightArgb,
    bool Bold,
    bool Italic,
    bool Underline,
    bool Strikethrough,
    TextAlignmentKind Alignment,
    double Width,
    double Height)
{
    public static EquationFormatSnapshot Capture(EquationNote eq) => new(
        eq,
        eq.FontFamily,
        eq.FontSize,
        eq.ColorArgb,
        eq.HighlightArgb,
        eq.Bold,
        eq.Italic,
        eq.Underline,
        eq.Strikethrough,
        eq.Alignment,
        eq.Width,
        eq.Height);

    public void Apply()
    {
        Equation.FontFamily = FontFamily;
        Equation.FontSize = FontSize;
        Equation.ColorArgb = ColorArgb;
        Equation.HighlightArgb = HighlightArgb;
        Equation.Bold = Bold;
        Equation.Italic = Italic;
        Equation.Underline = Underline;
        Equation.Strikethrough = Strikethrough;
        Equation.Alignment = Alignment;
        Equation.Width = Width;
        Equation.Height = Height;
    }
}

public sealed class RestyleEquationFormatAction(
    IReadOnlyList<EquationFormatSnapshot> before,
    IReadOnlyList<EquationFormatSnapshot> after) : IUndoableAction
{
    public string Description => "Format equation";

    public void Execute()
    {
        foreach (var snap in after) snap.Apply();
    }

    public void Undo()
    {
        foreach (var snap in before) snap.Apply();
    }
}

public sealed class AddImageAction(PageDocument document, ImagePlacement image) : IUndoableAction
{
    public string Description => "Insert image";
    public void Execute() { if (!document.Images.Contains(image)) document.Images.Add(image); }
    public void Undo() => document.Images.Remove(image);
}

public sealed class CropImageAction(
    ImagePlacement image,
    double oldX, double oldY, double oldW, double oldH,
    double oldL, double oldT, double oldR, double oldB,
    double newX, double newY, double newW, double newH,
    double newL, double newT, double newR, double newB) : IUndoableAction
{
    public string Description => "Crop image";

    public void Execute()
    {
        image.X = newX;
        image.Y = newY;
        image.Width = newW;
        image.Height = newH;
        image.CropLeft = newL;
        image.CropTop = newT;
        image.CropRight = newR;
        image.CropBottom = newB;
    }

    public void Undo()
    {
        image.X = oldX;
        image.Y = oldY;
        image.Width = oldW;
        image.Height = oldH;
        image.CropLeft = oldL;
        image.CropTop = oldT;
        image.CropRight = oldR;
        image.CropBottom = oldB;
    }
}

public sealed class AddEquationAction(PageDocument document, EquationNote equation) : IUndoableAction
{
    public string Description => "Insert equation";
    public void Execute() { if (!document.Equations.Contains(equation)) document.Equations.Add(equation); }
    public void Undo() => document.Equations.Remove(equation);
}

public sealed class EditEquationAction(
    EquationNote equation,
    string oldLatex, double oldFontSize, double oldW, double oldH, uint oldColor,
    string newLatex, double newFontSize, double newW, double newH, uint newColor) : IUndoableAction
{
    public string Description => "Edit equation";

    public void Execute()
    {
        equation.Latex = newLatex;
        equation.FontSize = newFontSize;
        equation.Width = newW;
        equation.Height = newH;
        equation.ColorArgb = newColor;
    }

    public void Undo()
    {
        equation.Latex = oldLatex;
        equation.FontSize = oldFontSize;
        equation.Width = oldW;
        equation.Height = oldH;
        equation.ColorArgb = oldColor;
    }
}

public sealed class AddCanvasLinkAction(PageDocument document, CanvasLink link) : IUndoableAction
{
    public string Description => "Insert link";
    public void Execute() { if (!document.Links.Contains(link)) document.Links.Add(link); }
    public void Undo() => document.Links.Remove(link);
}

public sealed class PasteItemsAction(
    PageDocument document,
    IReadOnlyList<InkStroke> strokes,
    IReadOnlyList<TextNote> notes,
    IReadOnlyList<ImagePlacement> images,
    IReadOnlyList<EquationNote> equations,
    IReadOnlyList<CanvasLink> links) : IUndoableAction
{
    public string Description => "Paste";

    public void Execute()
    {
        foreach (var s in strokes) if (!document.Strokes.Contains(s)) document.Strokes.Add(s);
        foreach (var n in notes) if (!document.TextNotes.Contains(n)) document.TextNotes.Add(n);
        foreach (var i in images) if (!document.Images.Contains(i)) document.Images.Add(i);
        foreach (var e in equations) if (!document.Equations.Contains(e)) document.Equations.Add(e);
        foreach (var l in links) if (!document.Links.Contains(l)) document.Links.Add(l);
    }

    public void Undo()
    {
        foreach (var s in strokes) document.Strokes.Remove(s);
        foreach (var n in notes) document.TextNotes.Remove(n);
        foreach (var i in images) document.Images.Remove(i);
        foreach (var e in equations) document.Equations.Remove(e);
        foreach (var l in links) document.Links.Remove(l);
    }
}

public sealed class TogglePdfCollapseAction(PdfPlacement pdf, bool newCollapsedState) : IUndoableAction
{
    private readonly bool _oldCollapsedState = pdf.IsCollapsed;
    public string Description => newCollapsedState ? "Collapse PDF" : "Expand PDF";

    public void Execute() => pdf.IsCollapsed = newCollapsedState;
    public void Undo() => pdf.IsCollapsed = _oldCollapsedState;
}

public sealed class DocumentSnapshotUndoAction(
    PageDocument document,
    string description,
    string beforeJson,
    string afterJson) : IUndoableAction
{
    public string Description => description;

    public void Execute() => Restore(afterJson);
    public void Undo() => Restore(beforeJson);

    private void Restore(string json)
    {
        var restored = System.Text.Json.JsonSerializer.Deserialize<PageDocument>(json);
        if (restored == null) return;

        document.Strokes.Clear();
        document.Strokes.AddRange(restored.Strokes);
        foreach (var s in document.Strokes) s.RecalculateBounds();

        document.TextNotes.Clear();
        document.TextNotes.AddRange(restored.TextNotes);
        document.Images.Clear();
        document.Images.AddRange(restored.Images);
        document.Equations.Clear();
        document.Equations.AddRange(restored.Equations);
        document.Links.Clear();
        document.Links.AddRange(restored.Links);
        document.TodoLists.Clear();
        document.TodoLists.AddRange(restored.TodoLists);
        document.Stopwatches.Clear();
        document.Stopwatches.AddRange(restored.Stopwatches);
        document.StopwatchResults.Clear();
        document.StopwatchResults.AddRange(restored.StopwatchResults);
        document.MediaItems.Clear();
        document.MediaItems.AddRange(restored.MediaItems);
        document.PdfPlacements.Clear();
        document.PdfPlacements.AddRange(restored.PdfPlacements);
        document.Layers.Clear();
        document.Layers.AddRange(restored.Layers);
        document.ActiveLayerId = restored.ActiveLayerId;
        document.PageLayout = restored.PageLayout;
    }
}
