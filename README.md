# BetterNotes

**A fast, clean, native Windows note-taking app** — built for handwritten notes, PDF annotation, and everyday organization, without the clutter or subscription.

![BetterNotes Screenshot](assets/screenshot.jpg)

---

## Download for Windows (64-bit)

Grab the latest version from **[Releases](https://github.com/Nexus-2-1/BetterNotes/releases/latest)**:

| Version | Best for | Download |
|---|---|---|
| **Windows Installer** *(Recommended)* | Everyday use — adds Start Menu shortcut, `.notes` file association, and automatic in-place updates | [BetterNotes-v1.1.0-Setup.exe](https://github.com/Nexus-2-1/BetterNotes/releases/latest) |
| **Portable** | USB drives or trying without installing — just double-click and run | [BetterNotes-v1.1.0-Portable.exe](https://github.com/Nexus-2-1/BetterNotes/releases/latest) |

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

## What's New in v1.1.0

- **Much Faster, Smoother Search** — Rebuilt search from the ground up across pages, sections, and entire notebooks. Searching PDFs, typed notes, and handwriting now runs smoothly in the background without freezing the app.
- **Faster Startup & Smarter Cloud Sync** — BetterNotes now opens directly into your last-used notebook and page with a live loading screen, and supports split-section notebooks so cloud sync only uploads the section you edited.
- **Better Touch & Pen Controls** — Long-press any page to open its menu or drag to reorder and indent it cleanly with touch, pen, or mouse.
- **Upgraded Widgets** — Copy, cut, duplicate, delete, and paste To-Do Lists, Stopwatches, and Stopwatch Results anywhere on your pages, and click a paused stopwatch to edit its time directly.
- **Improved OneNote Import & Stability** — Fixed page hierarchy and section imports when bringing in OneNote or `.notes` files, plus numerous reliability and crash fixes.

---

Licensed under the [MIT License](LICENSE).

