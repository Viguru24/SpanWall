<div align="center">

<img src="docs/screenshots/spanwall-logo.png" alt="SpanWall Logo" width="112" height="112" />

# SpanWall

**Multi-monitor Windows wallpaper manager with EDID physical-size spanning, Auto Smart layout, and hardware-accelerated GPU video wallpapers.**

[![Release v1.1.0](https://img.shields.io/badge/release-v1.1.0-1D4ED8?style=for-the-badge)](https://github.com/Viguru24/SpanWall/releases/latest)
[![.NET 8](https://img.shields.io/badge/.NET-8.0%20WPF-2563EB?style=for-the-badge)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-0EA5E9?style=for-the-badge)](#download-windows-exe)
[![Tests 18/18](https://img.shields.io/badge/xUnit%20Tests-18%20Passed-C69214?style=for-the-badge)](#build--test-from-source)

[Download Windows EXE](#-download-windows-exe) · [Screenshots](#-screenshots) · [Features](#-feature-highlights) · [Technical Review](#-architecture--technical-review) · [Build from Source](#-build--test-from-source)

</div>

---

## ⬇ Download Windows EXE

No .NET runtime installation required — `SpanWall.exe` is packaged as a standalone, self-contained Windows x64 single-file executable.

👉 **[Download SpanWall v1.1.0 (`SpanWall.exe`)](https://github.com/Viguru24/SpanWall/releases/latest)**

| Property | Value |
| :--- | :--- |
| **Asset** | `SpanWall.exe` (Windows 10 / 11 x64, self-contained single-file) |
| **Version** | `v1.1.0` |
| **Size** | `69.32 MB` (`72,685,201 bytes`) |
| **SHA-256** | `2510159E442D6F2CB0DB73CA2D57A928D9B676B8BDC4EEA34CB5C56C0DC3C7E8` |

> **Tip:** Run `SpanWall.exe` directly from any folder. To start silently in the system tray at login, enable **Start with Windows (in tray)** in the right sidebar (writes a per-user `HKCU\...\Run` entry with `--minimized`).

---

## 📸 Screenshots

### Main Dashboard — Auto Smart Layout & Live Multi-Monitor Preview
![SpanWall Main Dashboard](docs/screenshots/spanwall-main.png)

### Physical Span Preview & EDID Display Calibration
![SpanWall Physical Span and Display Calibration](docs/screenshots/spanwall-calibration.png)

### Per-Monitor Independent & Blur Fit Mode
![SpanWall Per-Monitor and Blur Fit Mode](docs/screenshots/spanwall-per-monitor.png)

---

## ✨ Feature Highlights

### Multi-Monitor Span Geometry & Auto Smart Layout
- **Auto Smart (`LayoutMode.AutoSmart`)**: Reads each image's dimensions via `ImageSharp` (`Image.Identify`) before rendering — panoramic images (`aspect >= 2.15`, such as 21:9 and 32:9) automatically switch to **Physical Span**, while standard 16:9, 4:3, and portrait images display **Per-Monitor** without unwanted zoom-in.
- **Smart Physical Span (`SmartPhysicalSpan`)**: Queries WMI EDID tables (`WmiMonitorBasicDisplayParams` and `WmiMonitorID`) to lay displays out in physical centimeters rather than raw pixels. Equalizes mismatched PPI monitors (for example, a 27" 1440p monitor beside a 27" 1080p monitor) so horizons align seamlessly across screens with zero vertical jump. Falls back cleanly to a 96-DPI estimate if EDID metadata is unavailable.
- **Pixel Exact Span, Per-Monitor & Mirror**: Full support for direct Windows virtual-desktop pixel coordinates (`PixelExactSpan`), distinct media per display (`PerMonitorIndependent`), and synchronized single-source fitting (`MirrorDuplicate`).
- **Bezel Gap & Per-Display Calibration**: Compensates for physical monitor frames (`0–80 mm` bezel gap slider) and lets you fine-tune each display's vertical alignment (`-50 mm` to `+50 mm`), plus global **Zoom** (`0.50×–2.00×`), **Horizontal Pan**, and **Vertical Offset** with a live preview canvas and gold horizon guide.
- **Fit Modes**: Choose between **Fill** (Lanczos3 resampling), **Blur Fit** (shared Gaussian-blurred backdrop spanning across monitors), or **Solid** background fill.

### Hardware-Accelerated GPU Video Wallpapers
- **DirectX / Media Foundation Desktop Layer (`DesktopVideoHostService`)**: Hosts hardware-decoded video playback directly behind Windows desktop icons using WPF `MediaElement` (leveraging GPU hardware decode such as NVIDIA NVDEC, and RTX Video Super Resolution / HDR when enabled in your GPU driver).
- **Windows 11 24H2+ & Windows 10/11 Compatibility**: Automatically detects Windows 11 24H2 / 26300+ layered `Progman` (`WS_CHILD` + `WS_EX_LAYERED` Z-ordered directly behind `SHELLDLL_DefView`) as well as classic Windows 10/11 (`21H2–23H2`) sibling `WorkerW` hierarchies.
- **Supported Video Formats**: `.mp4`, `.m4v`, `.mov`, `.mkv`, `.webm`, `.wmv`, `.avi`.
- **Smart Audio & Power Guards**: Mute toggle, volume slider, automatic muting of secondary monitor streams so dual videos never overlap audio, and automatic pause to ~0% GPU load during fullscreen apps/games (`SHQueryUserNotificationState`), workstation lock, system sleep, or battery power.
- **Static Backdrop Safety**: Renders a matching static frame via Windows `IDesktopWallpaper` COM underneath the video layer so Explorer never flashes a blank desktop on startup or exit.

### Rotation Engine, Library & Windows Integration
- **Non-Repeating Smart Shuffle**: Uses a Fisher-Yates shuffle bag (`RotationEngine`) that visits every eligible item once before repeating, avoids duplicating the last active item on rollover, and guarantees distinct images within multi-monitor batches. Also supports Filename A→Z, Date Newest, and Date Oldest with a 100-entry `Prev` / `Next` history stack.
- **Live Folder Watching & Filtering**: Watches multiple folders (with optional recursive subfolders) via debounced `FileSystemWatcher`s, supports drag-and-drop of files or folders, Favorites (`★`), Exclusions (`✕`), quick media filter pills (`All`, `Images`, `Videos`, `★`), search filtering, and a built-in generator for three `3840×1080` (32:9) sample panoramas.
- **Native Windows Polish**: Crisp White, Royal Blue & Metallic Gold daylight studio UI with custom DWM title bar, single-instance enforcement (re-launching restores the existing window), system tray icon with quick layout/playback menu, global hotkeys (`Ctrl+Alt+←`, `Ctrl+Alt+→`, `Ctrl+Alt+P`), and debounced display hotplug re-application.

---

## 🔍 Architecture & Technical Review

SpanWall is structured cleanly around small, single-responsibility services decoupled from the WPF UI layer:

- **Pure, Testable Core**: `SpanGeometryEngine`, `ImageRenderService`, `RotationEngine`, and `SettingsService` have no direct dependency on Win32 windows or live monitors, making their math, rendering, shuffle/pause rules, and atomic JSON persistence (`%APPDATA%\SpanWall\settings.json`) fast and reliable to unit test (`18/18` passing xUnit tests).
- **Resilient Windows Interop**: `WindowsWallpaperApplier` wraps `IDesktopWallpaper` COM with automatic skipping of disconnected/ghost monitor entries (`COMException` on `GetMonitorRECT`) and automatic COM client recreation if `explorer.exe` restarts. Rendered slices use incrementing revision filenames (`span_m{index}_r{rev}.png`) with automatic cleanup of older files so Windows always refreshes the desktop immediately.
- **High-Quality Image Pipeline**: Uses `SixLabors.ImageSharp` `3.1.12` with EXIF `AutoOrient()`, `Lanczos3` resampling for final native-resolution monitor slices, and `Bicubic` downscaling for thumbnails and blurred backdrops.

### Honest Technical Notes & Limitations
- **Video Codecs**: Video wallpaper playback uses Windows Media Foundation via WPF `MediaElement`. Standard `.mp4` (H.264/HEVC) plays out of the box on Windows 10/11; container/codec combinations like `.mkv` or `.webm` (VP9/AV1) rely on the corresponding Windows Media Foundation extensions installed on the machine.
- **Optional `ffmpeg` for Video Thumbnails**: `ThumbnailService` extracts video preview frames using `ffmpeg` if it is available on `PATH`. If `ffmpeg` is not installed, SpanWall gracefully generates a clean blue gradient placeholder card instead — playback itself does not require `ffmpeg`.
- **Auto Smart & Videos**: `AutoSmart` inspects image headers (`Image.Identify`) to detect panoramic aspect ratios (`>= 2.15`). Video files default to `PerMonitorIndependent` under `AutoSmart`; select **Physical Span** or **Pixel Span** explicitly to span a single video across multiple displays.
- **Test Scope**: Automated tests cover span geometry, ImageSharp native-resolution slicing, cache revision cleanup, sample generation, shuffle/history/pause guards, and settings round-tripping. Win32/COM desktop hosting (`DesktopVideoHostService`, `WindowsWallpaperApplier`) is validated interactively on Windows rather than mocked in unit tests.

---

## 🛠 Build & Test from Source

### Prerequisites
- Windows 10 or Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)

### Clone, Test & Run

```powershell
git clone https://github.com/Viguru24/SpanWall.git
cd SpanWall

# Run all xUnit unit tests (18 tests)
dotnet test SpanWall.sln

# Build and run in Release mode
dotnet run --project src\SpanWall\SpanWall.csproj -c Release
```

### Publish Standalone Single-File Windows EXE

```powershell
dotnet publish src\SpanWall\SpanWall.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

The standalone executable is written to `publish\SpanWall.exe`.

---

## 📁 Project Structure

```text
SpanWall/
├── SpanWall.sln
├── README.md
├── docs/
│   └── screenshots/
│       ├── spanwall-logo.png
│       ├── spanwall-main.png
│       ├── spanwall-calibration.png
│       └── spanwall-per-monitor.png
├── src/
│   └── SpanWall/
│       ├── SpanWall.csproj
│       ├── app.manifest                     # PerMonitorV2 DPI & long-path aware
│       ├── App.xaml / App.xaml.cs           # Single-instance mutex & DI wiring
│       ├── MainWindow.xaml / .xaml.cs       # Live preview canvas, library & settings UI
│       ├── Assets/
│       │   └── wallpaper.ico                # Multi-res White/Blue/Gold app icon
│       ├── Themes/
│       │   └── ObsidianTheme.xaml           # Crisp White, Royal Blue & Metallic Gold styles
│       ├── Interop/
│       │   ├── DesktopWallpaperCom.cs       # IDesktopWallpaper COM wrapper & retry logic
│       │   └── Win32Native.cs               # DWM titlebar, WorkerW/Progman, hotkeys, fullscreen API
│       ├── Models/
│       │   ├── MonitorInfo.cs               # Display pixel & EDID physical geometry record
│       │   ├── WallpaperModels.cs           # LayoutMode, FitMode, WallpaperItem, AppSettings
│       │   └── UiItems.cs                   # Observable UI view items
│       └── Services/
│           ├── SpanGeometryEngine.cs        # Physical/pixel span math, bezel gap & crop rects
│           ├── ImageRenderService.cs        # ImageSharp Lanczos3 slicer, blur fit & 32:9 samples
│           ├── DesktopVideoHostService.cs   # GPU MediaFoundation video layer (Win11 24H2 + WorkerW)
│           ├── MonitorService.cs            # COM display discovery + WMI EDID enrichment
│           ├── LibraryService.cs            # Folder scanner & debounced FileSystemWatcher
│           ├── ThumbnailService.cs          # Disk-cached JPEG thumbnails + ffmpeg video frames
│           ├── RotationEngine.cs            # Non-repeating SmartShuffle, history & pause guards
│           ├── SettingsService.cs           # Atomic JSON settings & local cache directories
│           ├── TrayIconService.cs           # System tray icon & White/Blue/Gold context menu
│           └── WindowsIntegrationService.cs # Startup registry, hotkeys, power/lock/hotplug events
└── tests/
    └── SpanWall.Tests/
        ├── SpanWall.Tests.csproj
        ├── SpanGeometryEngineTests.cs
        ├── ImageRenderServiceTests.cs
        ├── RotationEngineTests.cs
        └── SettingsServiceTests.cs
```
