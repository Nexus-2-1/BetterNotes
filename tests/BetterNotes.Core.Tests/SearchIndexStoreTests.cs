using System.Diagnostics;
using BetterNotes.Core.Models;
using BetterNotes.Core.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BetterNotes.Core.Tests;

public sealed class SearchIndexStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SearchIndexStore _store;

    public SearchIndexStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "BetterNotes_SearchTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "search_index.db");
        _store = new SearchIndexStore(_dbPath);
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void PdfTextCache_RoundTripsPerPageTextsAndFtsLookup()
    {
        string key = "emb:abc123";
        string[] pages = ["Page 1: Ohm's Law V = I * R", "Page 2: Kirchhoff's Current Law", ""];

        Assert.Null(_store.TryGetPdfPageTexts(key));
        _store.SavePdfPageTexts(key, pages);
        _store.LinkPagePdfArrayInFts("pagePdf1", key, pages);
        _store.Flush();

        var loaded = _store.TryGetPdfPageTexts(key);
        Assert.NotNull(loaded);
        Assert.Equal(pages, loaded);
        Assert.Equal(pages[1], _store.TryGetSinglePdfPageText(key, 1));

        // FTS5 trigram query must return the exact matching PDF page index (page 1 = Kirchhoff)
        var hits = _store.QueryFts("Kirchhoff");
        Assert.True(hits.TryGetValue("pagePdf1", out var match));
        Assert.Equal(1, match.PdfHits);
        Assert.Contains(1, match.MatchedPdfPages);
        Assert.DoesNotContain(0, match.MatchedPdfPages);
    }

    [Fact]
    public void PageSummariesBatch_AndShortPrefixQueries_WorkCleanly()
    {
        _store.SavePageSummary("p1", 1000L, "Hello quantum physics", ["emb:pdf1"]);
        _store.SavePageSummary("p2", 2000L, "Linear algebra notes", ["emb:pdf2", "emb:pdf3"]);
        _store.Flush();

        var batch = _store.GetPageSummariesBatch(["p1", "p2", "p3"]);
        Assert.Equal(2, batch.Count);
        Assert.Equal(1000L, batch["p1"].PageUpdatedTicks);
        Assert.Equal("Hello quantum physics", batch["p1"].TypedText);
        Assert.Equal(["emb:pdf1"], batch["p1"].PdfCacheKeys);
        Assert.Equal(2, batch["p2"].PdfCacheKeys.Length);

        // Short 2-char prefix query uses companion unicode61 prefix table
        var shortHits = _store.QueryFts("qu");
        Assert.True(shortHits.ContainsKey("p1"));
        Assert.False(shortHits.ContainsKey("p2"));

        // Substring trigram query (>= 3 chars) matches middle of word ("antum")
        var subHits = _store.QueryFts("antum");
        Assert.True(subHits.ContainsKey("p1"));
    }

    [Fact]
    public void Fts5Bm25Ranking_PrioritizesExactTextOverPrimaryInkOverAlternateInk()
    {
        _store.SavePageSummary("pageExact", 1L, "Thermodynamics lecture notes", []);
        _store.SavePageInkClusters("pageInkPrimary", 10L, [
            new SearchIndexStore.StoredInkCluster(
                100L, 0, 0,
                [new IndexedInkWord(["Thermodynamics", "Thermometer"], new WorldRect(0, 0, 80, 20))])
        ]);
        _store.SavePageInkClusters("pageInkAlt", 20L, [
            new SearchIndexStore.StoredInkCluster(
                200L, 0, 0,
                [new IndexedInkWord(["Thermometer", "Thermodynamics"], new WorldRect(0, 0, 80, 20))])
        ]);
        _store.Flush();

        var hits = _store.QueryFts("Thermodynamics");
        Assert.Equal(3, hits.Count);

        // SQLite BM25 returns negative numbers where MORE negative = BETTER rank
        Assert.True(hits["pageExact"].BestBm25Rank < hits["pageInkPrimary"].BestBm25Rank,
            $"Expected exact ({hits["pageExact"].BestBm25Rank}) < ink primary ({hits["pageInkPrimary"].BestBm25Rank})");
        Assert.True(hits["pageInkPrimary"].BestBm25Rank < hits["pageInkAlt"].BestBm25Rank,
            $"Expected ink primary ({hits["pageInkPrimary"].BestBm25Rank}) < ink alternate ({hits["pageInkAlt"].BestBm25Rank})");
    }

    [Fact]
    public void IncrementalInkClusters_AtomicGhostMatchCleanupRemovesErasedWords()
    {
        var clusters1 = new List<SearchIndexStore.StoredInkCluster>
        {
            new(111L, 10, 20, [new IndexedInkWord(["Kraft", "kraft"], new WorldRect(0, 0, 70, 25))]),
            new(222L, 100, 20, [new IndexedInkWord(["Energie"], new WorldRect(0, 0, 90, 25))])
        };

        _store.SavePageInkClusters("pageA", 9999L, clusters1);
        _store.Flush();

        Assert.True(_store.TryGetPageInkWordsIfCurrent("pageA", 9999L, out var words));
        Assert.Equal(2, words.Count);
        Assert.Equal("Kraft", words[0].Candidates[0]);
        Assert.Equal(10, words[0].BoundsWorld.Left);
        Assert.Equal("Energie", words[1].Candidates[0]);
        Assert.Equal(100, words[1].BoundsWorld.Left);
        Assert.True(_store.QueryFts("Energie").ContainsKey("pageA"));

        // Mismatched fingerprint must report not current
        Assert.False(_store.TryGetPageInkWordsIfCurrent("pageA", 8888L, out _));

        // Erase "Energie" (cluster 222) and write "Impuls" (cluster 333)
        var clusters2 = new List<SearchIndexStore.StoredInkCluster>
        {
            clusters1[0],
            new(333L, 10, 80, [new IndexedInkWord(["Impuls"], new WorldRect(0, 0, 80, 25))])
        };
        _store.SavePageInkClusters("pageA", 7777L, clusters2);
        _store.Flush();

        var storedClusters = _store.GetPageInkClusters("pageA");
        Assert.Equal(2, storedClusters.Count);
        Assert.True(storedClusters.ContainsKey(111L));
        Assert.True(storedClusters.ContainsKey(333L));
        Assert.False(storedClusters.ContainsKey(222L));

        // Zero ghost matches for erased word "Energie"; new word "Impuls" is immediately searchable!
        Assert.False(_store.QueryFts("Energie").ContainsKey("pageA"));
        Assert.True(_store.QueryFts("Impuls").ContainsKey("pageA"));

        var indexedIds = _store.GetIndexedInkPageIdsBatch(["pageA", "pageB"]);
        Assert.Contains("pageA", indexedIds);
        Assert.DoesNotContain("pageB", indexedIds);
    }

    [Fact]
    public void DeletePage_RemovesSummaryInkAndFtsEntries()
    {
        _store.SavePageSummary("del1", 123L, "sample unique text", []);
        _store.SavePageInkClusters("del1", 456L, [
            new SearchIndexStore.StoredInkCluster(1L, 0, 0, [new IndexedInkWord(["UniqueHandwriting"], new WorldRect(0, 0, 20, 20))])
        ]);
        _store.Flush();

        Assert.True(_store.QueryFts("UniqueHandwriting").ContainsKey("del1"));

        _store.DeletePage("del1");
        _store.Flush();

        Assert.Null(_store.TryGetPageSummary("del1"));
        Assert.Empty(_store.GetIndexedInkWordsForPage("del1"));
        Assert.False(_store.QueryFts("UniqueHandwriting").ContainsKey("del1"));
        Assert.False(_store.QueryFts("unique").ContainsKey("del1"));
    }

    [Fact]
    public void CorruptDatabase_AutoRecoversCleanlyWithoutCrashing()
    {
        string corruptPath = Path.Combine(_tempDir, "corrupt_index.db");
        File.WriteAllBytes(corruptPath, "NOT A VALID SQLITE FILE - CORRUPTED GARBAGE BYTES 0123456789"u8.ToArray());

        using var recovered = new SearchIndexStore(corruptPath);
        recovered.SavePageSummary("okPage", 42L, "Recovered database works perfectly", []);
        recovered.Flush();

        var hits = recovered.QueryFts("Recovered");
        Assert.True(hits.ContainsKey("okPage"));
    }

    [Fact]
    public void PoisonPillTables_RecordFailedPdfsAndPoisonInkClusters()
    {
        Assert.False(_store.IsFailedPdf("bad_pdf_sha"));
        _store.RecordFailedPdf("bad_pdf_sha", "FPDF_ERR_PASSWORD");
        _store.RecordPoisonInkCluster(987654321L, "WINRT_CRASH");
        _store.Flush();

        Assert.True(_store.IsFailedPdf("bad_pdf_sha"));
        Assert.True(_store.IsPoisonInkCluster(987654321L));
    }

    [Fact]
    public async Task ConcurrentReadersAndBatchedWriter_ZeroSqliteBusyErrors()
    {
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var writers = Enumerable.Range(0, 3).Select(w => Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 80; i++)
                {
                    string pid = $"conc_{w}_{i}";
                    _store.SavePageSummary(pid, i, $"Concurrent physics note {w} {i} Maxwell equations", []);
                    _store.SavePdfPageText($"pdf_{w}", i % 5, 5, $"PDF page {i} electromagnetics");
                }
            }
            catch (Exception ex) { errors.Add(ex); }
        })).ToArray();

        var readers = Enumerable.Range(0, 4).Select(rIdx => Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    _ = _store.QueryFts("Maxwell");
                    _ = _store.GetPageSummariesBatch(["conc_0_1", "conc_1_2"]);
                    if (rIdx < 0) break;
                }
            }
            catch (Exception ex) { errors.Add(ex); }
        })).ToArray();

        await Task.WhenAll(writers);
        _store.Flush();
        cts.Cancel();
        await Task.WhenAll(readers);

        Assert.Empty(errors);
        Assert.True(_store.QueryFts("Maxwell").Count >= 200);
    }

    [Fact]
    public void MovingInkParagraphByOffset_Produces100PercentClusterCacheHitAndShiftedBounds()
    {
        var originalStrokes = BuildSampleParagraphStrokes(offsetX: 50.0, offsetY: 80.0);
        var movedStrokes = BuildSampleParagraphStrokes(offsetX: 150.0, offsetY: 280.0); // (+100, +200)

        var clustersA = InkSearchHelpers.BuildSpatialClusters(originalStrokes);
        var clustersB = InkSearchHelpers.BuildSpatialClusters(movedStrokes);

        Assert.Single(clustersA);
        Assert.Single(clustersB);

        long fpA = InkSearchHelpers.ComputeClusterFingerprint(clustersA[0]);
        long fpB = InkSearchHelpers.ComputeClusterFingerprint(clustersB[0]);
        Assert.Equal(fpA, fpB); // 100% translation-invariant cache hit!

        var (oxA, oyA) = InkSearchHelpers.ComputeClusterOrigin(clustersA[0]);
        var (oxB, oyB) = InkSearchHelpers.ComputeClusterOrigin(clustersB[0]);
        Assert.Equal(100.0, oxB - oxA, precision: 2);
        Assert.Equal(200.0, oyB - oyA, precision: 2);

        // Saving at new origin reuses cached relative word and yields correctly shifted world bounds
        var relWords = new List<IndexedInkWord> { new(["Quantum"], new WorldRect(2, 3, 60, 22)) };
        _store.SavePageInkClusters("movePage", 1L, [new SearchIndexStore.StoredInkCluster(fpA, oxA, oyA, relWords)]);
        _store.Flush();

        var cached = _store.GetPageInkClusters("movePage");
        Assert.True(cached.TryGetValue(fpB, out var reused)); // 100% cache hit on moved cluster!

        _store.SavePageInkClusters("movePage", 2L, [new SearchIndexStore.StoredInkCluster(fpB, oxB, oyB, reused.RelativeWords)]);
        _store.Flush();

        Assert.True(_store.TryGetPageInkWordsIfCurrent("movePage", 2L, out var shiftedWords));
        Assert.Single(shiftedWords);
        Assert.Equal(oxB + 2.0, shiftedWords[0].BoundsWorld.Left, precision: 1);
        Assert.Equal(oyB + 3.0, shiftedWords[0].BoundsWorld.Top, precision: 1);
    }

    [Fact]
    public void UnderliningParagraph_PreFilterExcludesUnderlineAndPreservesClusterFingerprint()
    {
        var paragraph = BuildSampleParagraphStrokes(offsetX: 100.0, offsetY: 100.0);
        var baselineFiltered = InkSearchHelpers.ExtractHandwritingStrokes(paragraph);
        var baselineClusters = InkSearchHelpers.BuildSpatialClusters(baselineFiltered);
        Assert.Single(baselineClusters);
        long baselineFp = InkSearchHelpers.ComputeClusterFingerprint(baselineClusters[0]);

        // Add a long straight underline directly underneath the paragraph + a highlighter stroke
        var withAnnotations = new List<InkStroke>(paragraph);
        var underline = new InkStroke { Id = "underline", Tool = InkToolKind.Pen, ColorArgb = 0xFF000000 };
        for (int i = 0; i <= 20; i++)
        {
            underline.Points.Add(new InkPoint(95.0 + i * 15.0, 128.0 + (i % 2) * 0.5, 0.5f));
        }
        underline.RecalculateBounds();
        withAnnotations.Add(underline);

        var highlighter = new InkStroke { Id = "hl", Tool = InkToolKind.Highlighter, ColorArgb = 0x60FFFF00 };
        highlighter.Points.Add(new InkPoint(100, 110, 0.5f));
        highlighter.Points.Add(new InkPoint(300, 110, 0.5f));
        highlighter.RecalculateBounds();
        withAnnotations.Add(highlighter);

        var afterFiltered = InkSearchHelpers.ExtractHandwritingStrokes(withAnnotations);
        var afterClusters = InkSearchHelpers.BuildSpatialClusters(afterFiltered);

        Assert.Single(afterClusters);
        Assert.Equal(baselineFiltered.Count, afterFiltered.Count);
        Assert.Equal(baselineFp, InkSearchHelpers.ComputeClusterFingerprint(afterClusters[0]));
    }

    [Fact]
    public void Pathological50kPointScribble_DecimatedSafelyWithoutOomOrHang()
    {
        var scribble = new InkStroke { Id = "giant", Tool = InkToolKind.Pen, ColorArgb = 0xFF000000 };
        for (int i = 0; i < 50_000; i++)
        {
            double angle = i * 0.05;
            scribble.Points.Add(new InkPoint(200 + Math.Cos(angle) * 60, 200 + Math.Sin(angle) * 30, 0.5f));
        }
        scribble.RecalculateBounds();

        var sw = Stopwatch.StartNew();
        var normalized = InkSearchHelpers.NormalizeClusterForWinRt([scribble], maxTotalPoints: 4000, maxPointsPerStroke: 64);
        sw.Stop();

        Assert.Single(normalized);
        Assert.True(normalized[0].Points.Count <= 66);
        Assert.True(sw.ElapsedMilliseconds < 200, $"Decimation took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void InkSearchHelpers_SpatialClustering_PreservesOrderAndSplitsLargeClusters()
    {
        var strokes = new List<InkStroke>();
        for (int i = 0; i < 250; i++)
        {
            var s = new InkStroke { Id = $"s{i}", Tool = InkToolKind.Pen, ColorArgb = 0xFF000000 };
            s.Points.Add(new InkPoint(10 + (i % 50) * 8, 10 + (i / 50) * 18, 0.5f));
            s.Points.Add(new InkPoint(14 + (i % 50) * 8, 18 + (i / 50) * 18, 0.5f));
            s.RecalculateBounds();
            strokes.Add(s);
        }
        var far = new InkStroke { Id = "far1", Tool = InkToolKind.Pen, ColorArgb = 0xFF000000 };
        far.Points.Add(new InkPoint(1500, 1500, 0.5f));
        far.Points.Add(new InkPoint(1520, 1510, 0.5f));
        far.RecalculateBounds();
        strokes.Add(far);

        var clusters = InkSearchHelpers.BuildSpatialClusters(strokes);
        Assert.True(clusters.Count >= 4);
        Assert.All(clusters, c => Assert.True(c.Count <= 80));
        Assert.Equal(251, clusters.Sum(c => c.Count));

        long fp1 = InkSearchHelpers.ComputeStrokeFingerprint(strokes);
        long fp2 = InkSearchHelpers.ComputeStrokeFingerprint(strokes);
        Assert.Equal(fp1, fp2);
        Assert.NotEqual(0L, fp1);
    }

    [Fact]
    public void InkSearchHelpers_MatchInkWords_SupportsSingleAndMultiWordPhrases()
    {
        var words = new List<IndexedInkWord>
        {
            new(["Hallo", "Hello"], new WorldRect(0, 0, 50, 20)),
            new(["Welt"], new WorldRect(60, 0, 110, 20)),
            new(["Physik"], new WorldRect(0, 40, 60, 60))
        };

        var single = InkSearchHelpers.MatchInkWords(words, "p1", "hello");
        Assert.Single(single);

        var phrase = InkSearchHelpers.MatchInkWords(words, "p1", "Hallo Welt");
        Assert.Single(phrase);
        Assert.Equal(2, phrase[0].Rects.Count);
        Assert.Equal(0, phrase[0].FocusBounds.Left);
        Assert.Equal(110, phrase[0].FocusBounds.Right);
    }

    [Fact]
    public void Benchmark_Phase1Fts5QueryOn1000PageNotebook_Under15Ms()
    {
        // Populate 1,000 indexed pages + multi-page PDF chunks + handwritten ink chunks
        for (int i = 0; i < 1000; i++)
        {
            string pid = $"bench_page_{i}";
            string typed = i == 777
                ? "Lecture 777: Superconductivity and Meissner effect in YBCO ceramics."
                : $"Lecture {i}: General engineering mathematics, vectors, matrices, calculus, and circuits.";
            _store.SavePageSummary(pid, 1000 + i, typed, i % 50 == 0 ? [$"pdf_{i}"] : []);

            if (i % 50 == 0)
            {
                var pdfPages = new List<(int, string)>(10);
                for (int p = 0; p < 10; p++)
                {
                    string pt = (i == 500 && p == 7)
                        ? "Special chapter on Superconductivity and Cooper pairs."
                        : $"Standard textbook page {p} of document {i} discussing differential equations.";
                    pdfPages.Add((p, pt));
                }
                _store.LinkPagePdfPagesInFts(pid, $"pdf_{i}", pdfPages);
            }

            if (i % 20 == 0)
            {
                string inkWord = i == 320 ? "Superconductivity" : $"HandwrittenNote{i}";
                _store.SavePageInkClusters(pid, i + 1, [
                    new SearchIndexStore.StoredInkCluster(
                        i + 5000, 0, 0,
                        [new IndexedInkWord([inkWord, "Superconduct"], new WorldRect(0, 0, 100, 20))])
                ]);
            }
        }
        _store.Flush();

        // Warm up SQLite mmap/page cache with 1 query, then benchmark 10 consecutive Phase 1 queries
        _ = _store.QueryFts("Superconductivity");

        var sw = Stopwatch.StartNew();
        Dictionary<string, FtsPageMatch>? hits = null;
        for (int run = 0; run < 10; run++)
        {
            hits = _store.QueryFts("Superconductivity");
        }
        sw.Stop();

        double avgMs = sw.Elapsed.TotalMilliseconds / 10.0;
        Assert.NotNull(hits);
        Assert.Equal(3, hits!.Count);
        Assert.True(hits.ContainsKey("bench_page_777"));
        Assert.True(hits.ContainsKey("bench_page_500"));
        Assert.Contains(7, hits["bench_page_500"].MatchedPdfPages);
        Assert.True(hits.ContainsKey("bench_page_320"));
        Assert.True(avgMs < 15.0, $"Expected Phase 1 FTS5 query < 15 ms on 1,000-page notebook, got {avgMs:F2} ms");
    }

    private static List<InkStroke> BuildSampleParagraphStrokes(double offsetX, double offsetY)
    {
        var list = new List<InkStroke>();
        // 8 letter-like curved/vertical strokes forming a small handwritten word
        for (int i = 0; i < 8; i++)
        {
            double x0 = offsetX + i * 22.0;
            var s = new InkStroke { Id = $"letter_{i}", Tool = InkToolKind.Pen, ColorArgb = 0xFF000000 };
            s.Points.Add(new InkPoint(x0, offsetY, 0.5f));
            s.Points.Add(new InkPoint(x0 + 4, offsetY + 12, 0.6f));
            s.Points.Add(new InkPoint(x0 + 10, offsetY + 20, 0.6f));
            s.Points.Add(new InkPoint(x0 + 14, offsetY + 8, 0.5f));
            s.RecalculateBounds();
            list.Add(s);
        }
        return list;
    }
}
