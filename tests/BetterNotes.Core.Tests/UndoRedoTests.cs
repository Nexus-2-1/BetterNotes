using BetterNotes.Core.History;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class UndoRedoTests
{
    [Fact]
    public void UndoAndRedo_RestoreStrokesCorrectly()
    {
        var doc = new PageDocument { PageId = "p1" };
        var history = new UndoRedoManager();
        var stroke = new InkStroke { Points = [new InkPoint(0, 0), new InkPoint(10, 10)] };

        history.Execute(new AddStrokeAction(doc, stroke));
        Assert.Single(doc.Strokes);
        Assert.True(history.CanUndo);

        Assert.True(history.Undo());
        Assert.Empty(doc.Strokes);
        Assert.True(history.CanRedo);

        Assert.True(history.Redo());
        Assert.Single(doc.Strokes);
    }

    [Fact]
    public void MoveAndDeleteSelection_SupportCleanUndoRedo()
    {
        var doc = new PageDocument { PageId = "p1" };
        var history = new UndoRedoManager();
        var stroke = new InkStroke { Points = [new InkPoint(10, 20), new InkPoint(50, 60)] };
        var note = new TextNote { X = 100, Y = 120, Text = "Hello" };
        doc.Strokes.Add(stroke);
        doc.TextNotes.Add(note);

        history.Execute(new MoveSelectionAction([stroke], [note], 30, 40));
        Assert.Equal(40, stroke.Points[0].X);
        Assert.Equal(60, stroke.Points[0].Y);
        Assert.Equal(130, note.X);
        Assert.Equal(160, note.Y);

        history.Undo();
        Assert.Equal(10, stroke.Points[0].X);
        Assert.Equal(100, note.X);

        history.Execute(new DeleteSelectionAction(doc, [stroke], [note]));
        Assert.Empty(doc.Strokes);
        Assert.Empty(doc.TextNotes);

        history.Undo();
        Assert.Single(doc.Strokes);
        Assert.Single(doc.TextNotes);
    }

    [Fact]
    public void TransformAndRecolorSelection_SupportCleanUndoRedo()
    {
        var history = new UndoRedoManager();
        var stroke = new InkStroke
        {
            ColorArgb = 0xFF1E293B,
            BaseWidth = 2.0,
            Points = [new InkPoint(10, 10), new InkPoint(50, 50)]
        };
        var note = new TextNote { X = 20, Y = 20, Width = 100, Height = 50, FontSize = 14, ColorArgb = 0xFF1E293B };

        var beforeStroke = new StrokeGeometrySnapshot(stroke, [.. stroke.Points], stroke.BaseWidth);
        var afterStroke = new StrokeGeometrySnapshot(stroke, [new InkPoint(10, 10), new InkPoint(90, 90)], 4.0);
        var beforeNote = new TextNoteGeometrySnapshot(note, 20, 20, 100, 50, 14);
        var afterNote = new TextNoteGeometrySnapshot(note, 20, 20, 200, 100, 28);

        history.Execute(new TransformSelectionAction([beforeStroke], [afterStroke], [beforeNote], [afterNote]));
        Assert.Equal(90, stroke.Points[1].X);
        Assert.Equal(4.0, stroke.BaseWidth);
        Assert.Equal(200, note.Width);
        Assert.Equal(28, note.FontSize);

        history.Undo();
        Assert.Equal(50, stroke.Points[1].X);
        Assert.Equal(2.0, stroke.BaseWidth);
        Assert.Equal(100, note.Width);

        history.Execute(new RecolorSelectionAction(
            [(stroke, 0xFF1E293Bu, 0xFFDC2626u)],
            [(note, 0xFF1E293Bu, 0xFFDC2626u)]));
        Assert.Equal(0xFFDC2626u, stroke.ColorArgb);
        Assert.Equal(0xFFDC2626u, note.ColorArgb);

        history.Undo();
        Assert.Equal(0xFF1E293Bu, stroke.ColorArgb);
        Assert.Equal(0xFF1E293Bu, note.ColorArgb);
    }

    [Fact]
    public void RestyleThickness_LineStyle_And_TextBoxColors_UndoAndRedoCleanly()
    {
        var history = new UndoRedoManager();
        var stroke = new InkStroke
        {
            BaseWidth = 2.0,
            LineStyle = StrokeLineStyle.Solid,
            Points = [new InkPoint(0, 0), new InkPoint(40, 20)]
        };
        var note = new TextNote
        {
            BackgroundColorArgb = 0,
            BorderColorArgb = 0
        };

        history.Execute(new RestyleSelectionThicknessAction([(stroke, 2.0, 6.5)]));
        Assert.Equal(6.5, stroke.BaseWidth);
        history.Undo();
        Assert.Equal(2.0, stroke.BaseWidth);
        history.Redo();
        Assert.Equal(6.5, stroke.BaseWidth);

        history.Execute(new RestyleSelectionLineStyleAction([(stroke, StrokeLineStyle.Solid, StrokeLineStyle.Dots)]));
        Assert.Equal(StrokeLineStyle.Dots, stroke.LineStyle);
        history.Undo();
        Assert.Equal(StrokeLineStyle.Solid, stroke.LineStyle);

        history.Execute(new RecolorTextNoteBoxAction([(note, 0u, 0xFFFEF9C3u, 0u, 0xFF64748Bu)]));
        Assert.Equal(0xFFFEF9C3u, note.BackgroundColorArgb);
        Assert.Equal(0xFF64748Bu, note.BorderColorArgb);
        history.Undo();
        Assert.Equal(0u, note.BackgroundColorArgb);
        Assert.Equal(0u, note.BorderColorArgb);
    }

    [Fact]
    public void Images_Equations_Links_And_Paste_UndoRedoCleanly()
    {
        var doc = new PageDocument();
        var history = new UndoRedoManager();

        var img = new ImagePlacement { X = 10, Y = 20, Width = 200, Height = 120, EmbeddedAssetId = "abc" };
        var eq = new EquationNote { X = 30, Y = 40, Width = 140, Height = 50, Latex = @"\frac{1}{2}", FontSize = 22, ColorArgb = 0xFF000000u };
        var lnk = new CanvasLink { X = 50, Y = 60, Width = 150, Height = 32, DisplayText = "Docs", Url = "https://example.com" };

        history.Execute(new AddImageAction(doc, img));
        history.Execute(new AddEquationAction(doc, eq));
        history.Execute(new AddCanvasLinkAction(doc, lnk));
        Assert.Single(doc.Images);
        Assert.Single(doc.Equations);
        Assert.Single(doc.Links);

        history.Execute(new EditEquationAction(eq, eq.Latex, 22, 140, 50, 0xFF000000u, @"\sqrt{x}", 28, 120, 44, 0xFF2563EBu));
        Assert.Equal(@"\sqrt{x}", eq.Latex);
        history.Undo();
        Assert.Equal(@"\frac{1}{2}", eq.Latex);

        history.Execute(new MoveSelectionAction([], [], 15, 25, [img], [eq], [lnk]));
        Assert.Equal(25, img.X);
        Assert.Equal(65, eq.Y);
        Assert.Equal(65, lnk.X);
        history.Undo();
        Assert.Equal(10, img.X);
        Assert.Equal(40, eq.Y);

        history.Execute(new DeleteSelectionAction(doc, [], [], [img], [eq], [lnk]));
        Assert.Empty(doc.Images);
        Assert.Empty(doc.Equations);
        Assert.Empty(doc.Links);
        history.Undo();
        Assert.Single(doc.Images);
        Assert.Single(doc.Equations);
        Assert.Single(doc.Links);
    }

    [Fact]
    public void TransformSelectionAction_And_RestyleTextNoteBoxChromeAction_UndoRedoRotationAndBorderChrome()
    {
        var history = new UndoRedoManager();
        var note = new TextNote { X = 100, Y = 100, Width = 180, Height = 50, FontSize = 16, BorderThickness = 1.4, CornerRadius = 4.0, RotationDegrees = 0 };
        var img = new ImagePlacement { X = 200, Y = 150, Width = 120, Height = 90, RotationDegrees = 0 };

        var beforeNotes = new List<TextNoteGeometrySnapshot> { new(note, 100, 100, 180, 50, 16, 0) };
        var afterNotes = new List<TextNoteGeometrySnapshot> { new(note, 110, 95, 180, 50, 16, 30.0) };
        var beforeImages = new List<ImageGeometrySnapshot> { new(img, 200, 150, 120, 90, 0) };
        var afterImages = new List<ImageGeometrySnapshot> { new(img, 190, 160, 120, 90, 30.0) };

        history.Execute(new TransformSelectionAction([], [], beforeNotes, afterNotes, beforeImages, afterImages));
        Assert.Equal(30.0, note.RotationDegrees);
        Assert.Equal(30.0, img.RotationDegrees);

        history.Undo();
        Assert.Equal(0.0, note.RotationDegrees);
        Assert.Equal(0.0, img.RotationDegrees);

        history.Execute(new RestyleTextNoteBoxChromeAction([(note, 1.4, 3.5, 4.0, 18.0)]));
        Assert.Equal(3.5, note.BorderThickness);
        Assert.Equal(18.0, note.CornerRadius);

        history.Undo();
        Assert.Equal(1.4, note.BorderThickness);
        Assert.Equal(4.0, note.CornerRadius);
    }

    [Fact]
    public void EquationNote_DefaultsBorderless_And_SupportsBoxChromeAndTextFormattingUndoRedo()
    {
        var eq = new EquationNote { Latex = @"E = mc^2" };
        Assert.Equal(0u, eq.BorderColorArgb);
        Assert.Equal(0u, eq.BackgroundColorArgb);
        Assert.Equal(1.4, eq.BorderThickness);
        Assert.Equal(4.0, eq.CornerRadius);
        Assert.Equal("Cambria Math", eq.FontFamily);

        var history = new UndoRedoManager();

        history.Execute(new RecolorTextNoteBoxAction([], [(eq, 0u, 0xFFFEF9C3u, 0u, 0xFF2563EBu)]));
        Assert.Equal(0xFFFEF9C3u, eq.BackgroundColorArgb);
        Assert.Equal(0xFF2563EBu, eq.BorderColorArgb);
        history.Undo();
        Assert.Equal(0u, eq.BackgroundColorArgb);
        Assert.Equal(0u, eq.BorderColorArgb);

        history.Execute(new RestyleTextNoteBoxChromeAction([], [(eq, 1.4, 3.5, 4.0, 12.0)]));
        Assert.Equal(3.5, eq.BorderThickness);
        Assert.Equal(12.0, eq.CornerRadius);
        history.Undo();
        Assert.Equal(1.4, eq.BorderThickness);
        Assert.Equal(4.0, eq.CornerRadius);

        var before = EquationFormatSnapshot.Capture(eq);
        eq.FontFamily = "Arial";
        eq.FontSize = 32.0;
        eq.ColorArgb = 0xFFDC2626u;
        eq.HighlightArgb = 0xAAFEF08Au;
        eq.Bold = true;
        eq.Italic = true;
        eq.Underline = true;
        eq.Strikethrough = true;
        eq.Alignment = TextAlignmentKind.Left;
        eq.Width = 220.0;
        eq.Height = 64.0;
        var after = EquationFormatSnapshot.Capture(eq);

        history.RecordAlreadyExecuted(new RestyleEquationFormatAction([before], [after]));
        history.Undo();
        Assert.Equal("Cambria Math", eq.FontFamily);
        Assert.Equal(22.0, eq.FontSize);
        Assert.False(eq.Bold);
        Assert.False(eq.Underline);
        Assert.Equal(0u, eq.HighlightArgb);
        Assert.Equal(TextAlignmentKind.Center, eq.Alignment);

        history.Redo();
        Assert.Equal("Arial", eq.FontFamily);
        Assert.Equal(32.0, eq.FontSize);
        Assert.Equal(0xFFDC2626u, eq.ColorArgb);
        Assert.Equal(0xAAFEF08Au, eq.HighlightArgb);
        Assert.True(eq.Bold);
        Assert.True(eq.Italic);
        Assert.True(eq.Underline);
        Assert.True(eq.Strikethrough);
        Assert.Equal(TextAlignmentKind.Left, eq.Alignment);
    }
}
