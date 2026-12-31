# BetterNotes

**A fast, clean, native Windows note-taking app** — built for handwritten notes, PDF annotation, and everyday organization, without the clutter or subscription.

![BetterNotes Screenshot](assets/screenshot.jpg)

---

## Download for Windows (64-bit)

Grab the latest version from **[Releases](https://github.com/Nexus-2-1/BetterNotes/releases/latest)**:

| Version | Best for | Download |
|---|---|---|
| **Windows Installer** *(Recommended)* | Everyday use — adds Start Menu shortcut, `.notes` file association, and automatic in-place updates | [BetterNotes-v1.4.0-Setup.exe](https://github.com/Nexus-2-1/BetterNotes/releases/latest) |
| **Portable** | USB drives or trying without installing — just double-click and run | [BetterNotes-v1.4.0-Portable.exe](https://github.com/Nexus-2-1/BetterNotes/releases/latest) |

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

## What's New in v1.4.0

- **Interactive Image Cropping** — Select any image and click **Crop** (or right-click → **Crop Image**) to trim images non-destructively with draggable handles, aspect-ratio presets (`Free`, `Original`, `1:1`, `4:3`, `16:9`), Reset, and full Undo/Redo support. Cropping also carries over to PDF/SVG exports and image text OCR.
- **Full Equation Formatting & Editing** — Removed the default gray border around new equations. Selecting an equation now opens the **Text** formatting bar and box controls so you can customize font, size, bold/italic/underline/strikethrough, text colour, highlight, alignment, background fill, border colour, border thickness, and corner radius — while double-clicking or double-tapping an equation reliably reopens the Equation Editor.
- **Crisper Highlighters Over Text & PDFs** — Highlighters now blend naturally behind dark text, formulas, and PDFs so text stays sharp and readable instead of looking washed out.
- **AI Assistant Integration (Built-in MCP Server)** — Connect AI assistants directly to your notebooks via `BetterNotes.exe --mcp` (with a one-click **Copy MCP Config** card in Settings) to browse, search, read typed notes, PDF text, and handwriting, add notes/equations/to-do lists/PDFs, and export to PDF, SVG, `.notes`, or OneNote. Runs strictly on demand with nothing active in the background.
- **Smarter Stopwatch Result Placement** — Saving a stopwatch result now places the card right next to the stopwatch (on its left when the stopwatch is on the right half of the screen, and on its right otherwise) at the exact same size and scale.
- **Single-Instance Safety & Auto-Restart After Updates** — Opening BetterNotes while it is already running now brings the existing window to the front instead of launching a second conflicting copy, and in-app updates now automatically relaunch BetterNotes once installation finishes.

---

Licensed under the [MIT License](LICENSE).

