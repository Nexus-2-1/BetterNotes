using BetterNotes.Core.Models;

namespace BetterNotes.Core.Search;

public enum SearchScope
{
    Page = 0,
    Section = 1,
    Notebook = 2
}

/// <summary>
/// A single recognized handwritten word (with up to 4 top recognition candidates) and its bounds.
/// </summary>
public sealed record IndexedInkWord(
    IReadOnlyList<string> Candidates,
    WorldRect BoundsWorld);

/// <summary>
/// Per-page match breakdown streamed live to the UI during Page / Section / Notebook search.
/// Includes BM25 relevance score and exact matched PDF page indices for instant targeted highlighting.
/// </summary>
public sealed record PageSearchSummary(
    string PageId,
    string SectionId,
    string NotebookId,
    bool TitleMatch,
    int PdfHits,
    int TypedTextHits,
    int InkHits,
    double RankScore = 0.0,
    IReadOnlyList<int>? MatchedPdfPages = null)
{
    public int TotalContentHits => PdfHits + TypedTextHits + InkHits;
    public bool HasAnyMatch => TitleMatch || TotalContentHits > 0;
}

/// <summary>
/// Lightweight progress &amp; status update emitted from the dedicated background search worker.
/// </summary>
public sealed record SearchStatusUpdate(
    long Generation,
    string Query,
    SearchScope Scope,
    int ScannedPages,
    int TotalPages,
    bool IsComplete,
    bool IsIndexingInk);

/// <summary>
/// Batched UI payload flushed on a 40-50 ms window so fast Phase 2 scans never flood the UI message pump.
/// </summary>
public sealed record SearchUiBatch(
    long Generation,
    bool ResetExistingSummaries,
    IReadOnlyList<PageSearchSummary> Summaries,
    SearchStatusUpdate Status);

/// <summary>
/// Ranked FTS5 match result aggregated per page from <see cref="SearchIndexStore"/>.
/// </summary>
public sealed record FtsPageMatch(
    string PageId,
    int PdfHits,
    int TypedTextHits,
    int InkHits,
    double BestBm25Rank,
    List<int> MatchedPdfPages);
