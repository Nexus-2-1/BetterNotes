using BetterNotes.Core.Canvas;
using BetterNotes.Core.Import;
using BetterNotes.Core.Models;
using BetterNotes.Core.Sync;
using Xunit;

namespace BetterNotes.Core.Tests;

public sealed class NewFeaturesTests
{
    [Fact]
    public void A4Layout_StartsStrictlyBelowInsertedPdfs()
    {
        var doc = new PageDocument { PageLayout = PageLayoutMode.A4Portrait };
        var pdf = new PdfPlacement
        {
            OriginX = 40,
            OriginY = 40,
            Pages =
            [
                new PdfPageMetric { PageIndex = 0, WidthWorld = 794, HeightWorld = 1000, TopOffsetWorld = 0 }
            ]
        };
        doc.PdfPlacements.Add(pdf);

        double startY = doc.GetA4StartY();
        Assert.True(startY > 1040.0);

        var sheets = doc.GetA4SheetRects();
        Assert.NotEmpty(sheets);
        Assert.Equal(startY, sheets[0].Top, precision: 3);
        Assert.Equal(PageDocument.A4PortraitWidthWorld, sheets[0].Width, precision: 3);
        Assert.Equal(PageDocument.A4PortraitHeightWorld, sheets[0].Height, precision: 3);
    }

    [Fact]
    public void A4Landscape_SwapsWidthAndHeight()
    {
        var doc = new PageDocument { PageLayout = PageLayoutMode.A4Landscape };
        var (w, h) = doc.GetA4SheetSize();
        Assert.Equal(PageDocument.A4PortraitHeightWorld, w, precision: 3);
        Assert.Equal(PageDocument.A4PortraitWidthWorld, h, precision: 3);
    }

    [Fact]
    public void GraphGrouping_PreservesGroupIdAcrossStrokeAndLabels()
    {
        string gid = "grp1";
        var graph = new InkStroke { ShapeKind = CanvasShapeKind.Graph1Quadrant, GraphGroupId = gid };
        var label = new TextNote { Text = "x [s]", GraphGroupId = gid };
        Assert.Equal(graph.GraphGroupId, label.GraphGroupId);
    }

    [Fact]
    public void InsertSpace_SnapsBetweenPdfPagesByDefault_AndShiftsEverythingBelow()
    {
        var doc = new PageDocument();
        var pdf = new PdfPlacement
        {
            OriginX = 40,
            OriginY = 100,
            Pages =
            [
                new PdfPageMetric { PageIndex = 0, WidthWorld = 700, HeightWorld = 500, TopOffsetWorld = 0 },
                new PdfPageMetric { PageIndex = 1, WidthWorld = 700, HeightWorld = 500, TopOffsetWorld = 520 }
            ]
        };
        doc.PdfPlacements.Add(pdf);

        var noteAbove = new TextNote { X = 100, Y = 200, Height = 20, Text = "Above" };
        var noteBelow = new TextNote { X = 100, Y = 700, Height = 20, Text = "Below" };
        var todoBelow = new CanvasTodoList { X = 100, Y = 750 };
        var mediaBelow = new CanvasMediaItem { X = 100, Y = 800 };
        doc.TextNotes.AddRange([noteAbove, noteBelow]);
        doc.TodoLists.Add(todoBelow);
        doc.MediaItems.Add(mediaBelow);

        // Click near bottom of page 0 without Shift -> snaps between page 0 and page 1
        var res = CanvasInsertSpaceService.ResolveInsertY(doc, rawWorldY: 550, allowPdfSplit: false);
        Assert.True(res.SnappedBetweenPdfPages);
        Assert.False(res.WillSplitPdf);

        bool applied = CanvasInsertSpaceService.ApplyInsertSpace(doc, rawWorldY: 550, deltaY: 150, allowPdfSplit: false);
        Assert.True(applied);
        Assert.Equal(2, pdf.Pages.Count); // Not split
        Assert.Equal(0, pdf.Pages[0].TopOffsetWorld, precision: 2);
        Assert.Equal(670, pdf.Pages[1].TopOffsetWorld, precision: 2);
        Assert.Equal(200, noteAbove.Y, precision: 2);
        Assert.Equal(850, noteBelow.Y, precision: 2);
        Assert.Equal(900, todoBelow.Y, precision: 2);
        Assert.Equal(950, mediaBelow.Y, precision: 2);
    }

    [Fact]
    public void InsertSpace_WithShift_SplitsPdfPageIntoTwoCroppedSlices()
    {
        var doc = new PageDocument();
        var pdf = new PdfPlacement
        {
            OriginX = 40,
            OriginY = 100,
            Pages =
            [
                new PdfPageMetric { PageIndex = 0, WidthWorld = 700, HeightWorld = 600, TopOffsetWorld = 0 }
            ]
        };
        doc.PdfPlacements.Add(pdf);

        // Split right in the middle of page 0 (OriginY=100, Height=600 -> MidY=400)
        bool applied = CanvasInsertSpaceService.ApplyInsertSpace(doc, rawWorldY: 400, deltaY: 200, allowPdfSplit: true);
        Assert.True(applied);
        Assert.Equal(2, pdf.Pages.Count);

        Assert.Equal(0, pdf.Pages[0].PageIndex);
        Assert.Equal(0.0, pdf.Pages[0].CropTopFraction, precision: 3);
        Assert.Equal(0.5, pdf.Pages[0].CropBottomFraction, precision: 3);
        Assert.Equal(300.0, pdf.Pages[0].HeightWorld, precision: 2);

        Assert.Equal(0, pdf.Pages[1].PageIndex);
        Assert.Equal(0.5, pdf.Pages[1].CropTopFraction, precision: 3);
        Assert.Equal(1.0, pdf.Pages[1].CropBottomFraction, precision: 3);
        Assert.Equal(300.0, pdf.Pages[1].HeightWorld, precision: 2);
        Assert.Equal(500.0, pdf.Pages[1].TopOffsetWorld, precision: 2);
    }

    [Fact]
    public void DropFileClassifier_DetectsVideoAndAudioFiles()
    {
        Assert.Equal(DroppedFileKind.Video, DropFileClassifier.Classify("lecture.mp4"));
        Assert.Equal(DroppedFileKind.Video, DropFileClassifier.Classify("clip.WEBM"));
        Assert.Equal(DroppedFileKind.Audio, DropFileClassifier.Classify("voice_memo.mp3"));
        Assert.Equal(DroppedFileKind.Audio, DropFileClassifier.Classify("recording.wav"));
        Assert.True(DropFileClassifier.IsSupported("lecture.mp4"));
        Assert.True(DropFileClassifier.IsSupported("recording.m4a"));
    }

    [Fact]
    public void SyncMerger_MergesMediaItemsAndPageLayout()
    {
        var baseline = new PageDocument { PageId = "p1", PageLayout = PageLayoutMode.Infinite };
        var updated = new PageDocument { PageId = "p1", PageLayout = PageLayoutMode.A4Portrait };
        updated.MediaItems.Add(new CanvasMediaItem
        {
            Id = "m1",
            Kind = MediaItemKind.YouTube,
            Title = "Demo",
            SourceUrl = "https://youtu.be/dQw4w9WgXcQ"
        });

        var delta = NotebookSyncMerger.ComputePageDelta(baseline, updated, DateTime.UtcNow.Ticks);
        Assert.NotNull(delta);
        Assert.Equal(PageLayoutMode.A4Portrait, delta.PageLayout);
        Assert.Single(delta.UpsertedMediaItems);

        var target = new PageDocument { PageId = "p1", PageLayout = PageLayoutMode.Infinite };
        var (changed, _) = NotebookSyncMerger.ApplyPageDelta(
            target,
            delta,
            "devA",
            new Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)>());
        Assert.True(changed);
        Assert.Equal(PageLayoutMode.A4Portrait, target.PageLayout);
        Assert.Single(target.MediaItems);
        Assert.Equal("Demo", target.MediaItems[0].Title);
    }

    [Fact]
    public void DateTimeStamp_SetPlainTextPreservingStyle_KeepsColorAndAlignment()
    {
        var note = new TextNote
        {
            Text = "12:00:00",
            IsDateTimeStamp = true,
            AutoUpdateDateTime = true,
            Paragraphs =
            [
                new RichTextParagraph
                {
                    Alignment = TextAlignmentKind.Right,
                    Runs =
                    [
                        new RichTextRun
                        {
                            Text = "12:00:00",
                            ColorArgb = 0xFFDC2626u,
                            Bold = true,
                            FontSize = 22.0
                        }
                    ]
                }
            ]
        };

        note.SetPlainTextPreservingStyle("12:00:01");

        Assert.Equal("12:00:01", note.Text);
        Assert.Single(note.Paragraphs);
        Assert.Equal(TextAlignmentKind.Right, note.Paragraphs[0].Alignment);
        Assert.Single(note.Paragraphs[0].Runs);
        Assert.Equal("12:00:01", note.Paragraphs[0].Runs[0].Text);
        Assert.Equal(0xFFDC2626u, note.Paragraphs[0].Runs[0].ColorArgb);
        Assert.True(note.Paragraphs[0].Runs[0].Bold);
        Assert.Equal(22.0, note.Paragraphs[0].Runs[0].FontSize);
    }

    [Fact]
    public void PageLayers_DefaultAndSyncMergeWorkCleanly()
    {
        var doc = new PageDocument { PageId = "p_layers" };
        doc.EnsureDefaultLayer();
        Assert.Single(doc.Layers);
        Assert.Equal(CanvasLayer.DefaultLayerId, doc.ActiveLayerId);
        Assert.Equal(CanvasLayer.DefaultLayerId, doc.ResolveLayerId(null));

        var layer2 = new CanvasLayer { Id = "layer_2", Name = "Layer 2", IsVisible = false, Opacity = 0.45 };
        doc.Layers.Add(layer2);
        doc.ActiveLayerId = layer2.Id;

        var baseline = new PageDocument { PageId = "p_layers" };
        baseline.EnsureDefaultLayer();
        var delta = NotebookSyncMerger.ComputePageDelta(baseline, doc, DateTime.UtcNow.Ticks);
        Assert.NotNull(delta.Layers);
        Assert.Equal(2, delta.Layers!.Count);

        var target = new PageDocument { PageId = "p_layers" };
        target.EnsureDefaultLayer();
        var (changed, _) = NotebookSyncMerger.ApplyPageDelta(
            target, delta, "dev1",
            new Dictionary<string, (long Ticks, string DeviceId, bool IsDeleted)>());
        Assert.True(changed);
        Assert.Equal(2, target.Layers.Count);
        Assert.False(target.Layers[1].IsVisible);
        Assert.Equal(0.45, target.Layers[1].Opacity, precision: 3);
    }

    [Fact]
    public void PdfPlacement_AutomaticallyGetsDedicatedPdfLayerBelowDrawingLayer()
    {
        var doc = new PageDocument { PageId = "p_pdf_layer" };
        var pdf = new PdfPlacement
        {
            DisplayName = "Lecture01.pdf",
            Pages = [new PdfPageMetric { PageIndex = 0, WidthWorld = 700, HeightWorld = 900 }]
        };
        doc.PdfPlacements.Add(pdf);
        doc.EnsureDefaultLayer();

        Assert.Equal(2, doc.Layers.Count);
        Assert.True(doc.Layers[0].IsPdfLayer);
        Assert.Equal("Lecture01", doc.Layers[0].Name);
        Assert.Equal(doc.Layers[0].Id, pdf.LayerId);

        // Active layer defaults to the non-PDF drawing layer above the PDF
        Assert.False(doc.Layers[1].IsPdfLayer);
        Assert.Equal(doc.Layers[1].Id, doc.ActiveLayerId);
    }
}
