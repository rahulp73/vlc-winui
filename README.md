# VLC WinUI (Portable, Zero System Installs)

A native **WinUI 3 + LibVLC 3.0.24** desktop media player keeping **VLC Media Player's classic layout, menus, right-click menu, and muscle memory** — with native **Windows 11 WinUI 3 Fluent components** (Mica backdrop, translucent overlays, Segoe Fluent Icons, GPU transitions, live **Windows 11 System Accent Color** & **Light/Dark theme** tracking, hardware-accelerated Direct3D11 `SwapChainPanel`, dense/standard spacing toggle, clickable total/remaining time toggle, middle-ellipsis title bar, and single-window fullscreen).

> **Unofficial project:** This repository contains **zero** VideoLAN icons or Microsoft/LibVLC binary files. External assets are linked via the shallow [`external/vlc`](https://github.com/videolan/vlc) (`3.0.x`) git submodule, and SDK/NuGet binaries are pinned in `VlcWinUI.csproj`.

## Clone, Setup, Build & Run
```powershell
git clone --recurse-submodules --shallow-submodules <your-repo-url>
cd vlc-winui
.\setup.ps1   # Initializes submodule if needed, installs portable .NET 8 SDK, restores pinned NuGet packages
.\build.ps1   # Generates Assets\ from external/vlc, builds win-x64 app, merges resources.pri
.\run.ps1      # Launches VLC WinUI
.\package.ps1  # Builds Release & compiles dist\VLC-WinUI-1.0.0-Setup.exe (Inno Setup)
```

## 100% Disposable / Portable Setup
Everything lives strictly inside the repository folder:
- `external\vlc\` — shallow git submodule of `videolan/vlc` (`3.0.x`) used to extract the official normal & Christmas Santa-hat cone icons (`DayOfYear >= 354`, matching VLC's `QT_XMAS_JOKE_DAY`)
- `.dotnet\` — portable .NET 8.0.428 SDK (`-NoPath`, zero registry or PATH changes)
- `.nuget\` — isolated NuGet package cache (`WindowsAppSDK 1.7.250909003`, `Microsoft.Windows.SDK.BuildTools 10.0.26100.1742`, `LibVLCSharp.WinUI 3.10.2`, `VideoLAN.LibVLC.Windows 3.0.24`)
- `.dotnet_home\` — isolated .NET CLI home
- `Assets\`, `bin\`, `obj\` — generated at build time (gitignored)

**To remove everything completely:** close the app and delete the `vlc-winui` folder.

## Shortcuts (Classic VLC)
- `Space` — Play / Pause · `S` — Stop · `P` / `N` — Previous / Next · `E` — Next Frame · `T` — Time OSD
- `Shift+Left` / `Shift+Right` — Seek −5s / +5s · `Left` / `Right` — Seek −10s / +10s
- `Ctrl+Left` / `Ctrl+Right` — Seek −1m / +1m · `Ctrl+Alt+Left` / `Ctrl+Alt+Right` — Seek −5m / +5m · `Ctrl+T` — Go to Time
- `Up` / `Down` (or wheel on video/volume) — Volume ±5% (up to `200%`) · `M` — Mute · `F` / double-click video — Fullscreen · `Esc` — Exit Fullscreen
- Mouse wheel on seek bar — Seek ±5s (`Shift` = ±2s, `Ctrl` = ±30s)
- `A` — Cycle Aspect Ratio · `C` — Cycle Crop · `Z` — Cycle Zoom
- `V` — Cycle Subtitle Track · `B` — Cycle Audio Track
- `G` / `H` — Subtitle Delay −50 / +50 ms · `J` / `K` — Audio Delay −50 / +50 ms
- `[` / `]` — Speed −0.25× / +0.25× · `−` / `+` / `=` — Speed −0.10× / +0.10× / Reset `1.00×`
- `L` / `R` — Cycle Loop / Toggle Shuffle · `Shift+S` — Snapshot
- `Ctrl+O` / `Ctrl+Shift+O` — Open File / Multiple Files · `Ctrl+F` — Open Folder · `Ctrl+D` — Open Disc · `Ctrl+N` — Open Network Stream
- `Ctrl+Y` — Save Playlist (`.m3u`) · `Ctrl+L` — Playlist drawer · `Ctrl+E` — 10-Band Equalizer
- `Ctrl+Shift+S` — Track Synchronization · `Ctrl+I` — Media Info · `Ctrl+H` — Minimal Interface · `F1` — Shortcuts

Right-click anywhere on the video for the VLC-matched context menu (`Pause`/`Play`, `Stop`, `Previous`, `Next`, `Record` | `Audio`, `Video`, `Subtitle`, `Playback` | `View`, `Tools`, `Playlist`, `Open Media` | `Quit`; shortcut hints stay in the top menu bar). `A→B Loop` and `Next Frame` live under **View → Advanced Controls**, audio/subtitle delays under **Tools → Track Synchronization**, equalizer under **Tools → Effects and Filters**, and subtitle font/style under **Tools → Preferences**. Click the total duration on the seek bar to toggle between total and remaining time; preferences are saved portably in `settings.txt`.

## Roadmap / Known Limitations
- **LibVLC 4.0 migration (when stable):** Staying on stable `LibVLC 3.0.24` until VideoLAN ships an official `4.0` release. Upgrading to `4.0` will unlock native **`Record`**, improved **Program / subtitle / track** APIs, modern GPU rendering callbacks, and better seeking.
- **Disabled placeholders on LibVLC 3.0.24:** `Playback → Program`, `Playback → Record`, `Video → Set as Wallpaper`, `Media → Open Capture Device...` / `Convert / Save...` / `Stream...`, `Tools → VLM Configuration` / `Program Guide` / `Plugins and extensions` / `Customize Interface...`, and `View → Add Interface`.
- **Omitted OpenGL visualizations (`Audio → Visualizations`):** `projectM` and `3D spectrum` are intentionally left out (not shown even disabled) because they call `vlc_gl_surface_Create`, which opens a separate OpenGL popup window instead of rendering inside WinUI 3's D3D11 `SwapChainPanel` like `Spectrometer`, `Scope`, `Spectrum`, `VU meter`, and `Goom`.
- **Known issues / deferred:** Seeking has slight delay/latency on LibVLC 3.0.24; `Tools → Preferences` covers Subtitles / OSD plus Direct3D11 HDR Output Mode (`auto`/`generate` — NVIDIA True HDR gated to `VEN_10DE` 545+) and Video Upscaling Mode (`linear`/`point`/`processor` + GPU-gated `NVIDIA RTX VSR`, `Intel VSR`, `AMD AMF HQ Scaler` with live `source → output` feedback in the top-right pill / Codec Info / Messages) — Dolby Vision Profile 5 and full multi-tab preferences remain deferred; **`VLsub`** dialog is built against OpenSubtitles.com REST API v1 (requires user's free API key + login in `Show config` — live test confirmed legacy `api.opensubtitles.org/xml-rpc` allows anonymous search but returns a VIP-only stub `.srt` on download).
- **Planned / backlog (already shipped in LibVLC 3.0.24):**
  - *Audio:* HDMI/SPDIF passthrough (`mmdevice-passthrough`), Compressor / Night Mode (`compressor`), Volume Normalization (`normvol`), Spatializer (`spatializer`), Stereo Widener (`stereo_widen`), Pitch-preserving speed (`scaletempo` / `scaletempo_pitch`), Audio Output Module (`aout`: `mmdevice` / `directsound` / `waveout`).
  - *Video:* Video Adjust (`adjust`: brightness/contrast/hue/saturation/gamma), Sharpen (`sharpen`), Film Denoise (`hqdn3d`), Debanding (`gradfun`), Rotate / Mirror (`transform`), Hardware Decoding (`avcodec-hw`), D3D11 HW subtitle blending (`direct3d11-hw-blending`).
  - *Playback:* Network / Disc caching (`network-caching`, `disc-caching`).

## Credits
- **VideoLAN / VLC** (`videolan/vlc`) — LibVLC engine and official cone artwork (sourced via submodule, not committed here).
- **LibVLCSharp** (`LibVLCSharp.WinUI`) — .NET / WinUI 3 bindings for LibVLC.
- **Microsoft Windows App SDK** — native WinUI 3 Fluent controls and Mica backdrop.
