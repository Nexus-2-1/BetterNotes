# BetterNotes

**A fast, clean, native Windows note-taking app** — built for handwritten notes, PDF annotation, and everyday organization, without the clutter or subscription.

![BetterNotes Screenshot](assets/screenshot.jpg)

---

## Download for Windows (64-bit)

Grab the latest version from **[Releases](https://github.com/Nexus-2-1/BetterNotes/releases/latest)**:

| Version | Best for | Download |
|---|---|---|
| **Windows Installer** *(Recommended)* | Everyday use — adds Start Menu shortcut, `.notes` file association, and automatic in-place updates | [BetterNotes-v1.3.0-Setup.exe](https://github.com/Nexus-2-1/BetterNotes/releases/latest) |
| **Portable** | USB drives or trying without installing — just double-click and run | [BetterNotes-v1.3.0-Portable.exe](https://github.com/Nexus-2-1/BetterNotes/releases/latest) |

> **Automatic Updates:** BetterNotes checks GitHub for new releases and asks before downloading, upgrading your installed copy seamlessly in place.

---

## Why BetterNotes?

- **Natural Pen, Touch & Mouse Feel**
  - Pressure-sensitive stylus ink with **hold-to-shape** snapping (draw a circle, rectangle, line, or arrow and hold to snap it cleanly) and a **scratch-out gesture** to erase mistakes naturally.
  - Customize your own **Pen, Marker, and Eraser** toolbar with any color, transparency, and thickness.
  - **Touch** is always smooth panning & pinch-to-zoom; **Pen** draws; **Mouse** selects, moves, and types — no constant mode switching.
- **Effortless PDF Annotation & Search**
  - Drop any PDF onto a page (even hundreds of pages long) — pages stay razor-sharp at any zoom level without slowing down your PC.
  - Search across **PDF text, typed notes, and your own handwriting** instantly with `Ctrl+F`.
- **Clean, Portable Notebooks + Cloud Sync**
  - Every notebook is a single **`.notes`** file you can copy, move, back up, or share like any normal document.
  - Put a `.notes` file inside **OneDrive, Google Drive, Dropbox, iCloud, or Nextcloud** and BetterNotes automatically keeps edits in sync across your PCs without creating duplicate conflict copies.
- **Bring Your OneNote Notes With You**
  - Import existing OneNote **`.one`** and **`.onepkg`** files, or export your pages to PDF, images, or `.one`.
- **More Than Just Ink**
  - Add **rich text boxes**, **math equations**, **clickable links** to other pages or exact spots on a canvas, **interactive To-Do Lists**, and **Stopwatches** right onto your notes.
  - Pick your favorite **theme** (Dark or Light), **paper style** (Blank, Ruled, Grid, or Dots with custom colors), and **sidebar layout** (left, right, or top tabs).

---

<details>
<summary>For Developers: Building from Source</summary>

Requires **.NET 9 SDK** on Windows 10/11 (`x64`):

```powershell
# Run locally
dotnet run --project src\BetterNotes.App\BetterNotes.App.csproj

# Run tests
dotnet test BetterNotes.sln -c Release

# Publish single-file portable executable
dotnet publish src\BetterNotes.App\BetterNotes.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish\BetterNotes
```

To compile the Windows installer, build `installer\BetterNotes.iss` with [Inno Setup 6](https://jrsoftware.org/isinfo.php).

</details>

---

## What's New in v1.3.0

- **16 Languages** — Switch BetterNotes live between English, German, French, Italian, Spanish, Portuguese, Dutch, Polish, Swedish, Norwegian, Danish, Finnish, Czech, Chinese (Simplified), Japanese, and Korean in Settings.
- **Layers** — Organize notes across multiple layers from the collapsible Layers menu above the zoom bar — add, reorder, rename, hide/show, and adjust layer opacity, with PDFs automatically placed on their own layer and per-tool layer scope for Selection and Eraser.
- **A4 Page Layout** — Choose between Infinite canvas, A4 Portrait, and A4 Landscape with paper backgrounds clipped neatly inside each A4 sheet and exact 1:1 A4 PDF export.
- **Insert Space Tool** — Drag down or up anywhere on a page to shift notes, shapes, widgets, and PDFs cleanly (snaps between PDF pages by default, or hold `Shift` to split a PDF page).
- **Image OCR (Search & Copy Text)** — Search text inside embedded images and drag-select or right-click to copy text straight from photos and screenshots.
- **Video, Audio & YouTube** — Embed local video and audio files directly in your notebook or insert YouTube videos with inline playback and fullscreen support.
- **Saved Handwriting Stamps & Live Date/Time Stamps** — Save signatures or frequently used drawings as reusable stamps, and insert formatted Date/Time stamps with optional live auto-update.
- **Graph Axis Labels & SVG Export** — Automatically prompt to add axis names, units, and numbered ticks after drawing XY/XYZ graphs, and export pages, sections, or notebooks as crisp `.svg` files.
- **Bug Fixes & Polish** — Fixed stopwatch time jumps during cloud sync, improved theme-matched dropdowns, and refined UI responsiveness.

---

Licensed under the [MIT License](LICENSE).

