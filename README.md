<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="Reeled/Assets/light-banner.svg">
    <source media="(prefers-color-scheme: light)" srcset="Reeled/Assets/dark-banner.svg">
    <img alt="Reeled" src="Reeled/Assets/dark-banner.svg" width="420">
  </picture>
</p>

<p align="center">
  A local video player, clip editor, and library manager for gameplay clips on Windows.
</p>

<p align="center">
  <a href="https://github.com/k25jura/Reeled/releases/latest"><b>Download the latest release</b></a>
  &nbsp;·&nbsp;
  <a href="docs/shortcuts.md">Keyboard &amp; Mouse Shortcuts</a>
</p>

**Reeled** is built for gameplay recordings from NVIDIA ShadowPlay, OBS Studio, Medal, SteelSeries Moments, and similar tools. Instead of digging through folders or opening clips one by one in a basic media player, you get one place to browse your clips, watch them with multi-track audio and bookmark markers, edit highlights, and share them to Discord in a couple of clicks.

<p align="center">
  <img src=".github/assets/screenshots/library.png" alt="Reeled library showing date-grouped gameplay clips and the watch folder switcher" width="900">
</p>

## Features

### Library & Folders
- **Auto-updating folders**: Point Reeled at your recording folders and new, renamed, or deleted clips appear automatically.
- **Fast browsing & search**: Browse as thumbnail cards or a sortable list, group by date, filter by folder or tags, and keep multiple folders open in tabs.
- **Tags & game icons**: Organize clips with custom tags and icons. Game folders can automatically pull their game icon from Steam (or SteamGridDB / IGDB if you add your own keys).
- **Easy file management**: Multi-select clips to copy, cut, paste, or drag them between folders, File Explorer, and Discord. Deleted clips always go safely to the Recycle Bin.
- **Favorites, Moments & Shared**: Dedicated views for starred clips, bookmarked highlights, and clips you've already shared.
- **Keyboard friendly**: Browse, open, rename, and delete clips without touching the mouse.

<p align="center">
  <img src=".github/assets/screenshots/library-list.png" alt="Reeled library list view with multi-select action bar and tags filter menu" width="900">
</p>

### Video Player
- **Smooth playback & scrubbing**: Scrub smoothly through recordings, step frame by frame, change speed, take snapshots, loop any A-B section, or pop out a mini player.
- **Multi-track audio & volume boost**: Mix multiple audio tracks at once (like game audio + mic + Discord), boost quiet clips past 100%, switch output devices, or tweak sound with a 10-band equalizer.
- **Subtitles & picture controls**: Load SRT, VTT, or ASS subtitles with live styling, and adjust brightness, contrast, saturation, aspect ratio, or audio/subtitle sync on the fly.
- **Clip Queue**: Slide out the queue (`Q`) to jump between clips, sort, shuffle, or drag to reorder without leaving the player.
- **Auto-pause music**: Automatically pauses Spotify or other background music while a clip plays and resumes it when you're done.

<p align="center">
  <img src=".github/assets/screenshots/player.png" alt="Reeled video player playing a Counter-Strike 2 clip with the Clip Queue sidebar and right-click menu open" width="900">
</p>

### Clip Editor
- **Multi-track timeline**: Trim, split, layer, and rearrange video, image, audio, and text clips with snapping and undo/redo.
- **Instant live preview**: Scrub and preview edits, overlays, and effects in real time without waiting for slow preview renders.
- **Motion & keyframes**: Animate position, scale, rotation, opacity, and effects over time.
- **Effects & color presets**: Add mirror, invert, pixelate, RGB split, fisheye, vignette, sepia, sharpen, or quick color presets.
- **Captions & text**: Add styled text with any installed font, gradients, outlines, backgrounds, and drop shadows.
- **Speed, audio & export**: Speed up or slow down clips, adjust audio volume or mute tracks, save `.reeledproject` projects to finish later, export straight to video, or send directly to Share.
- **Projects page & drafts**: Find your projects in the library with a thumbnail and last edit. Unsaved work is kept as a draft if the app closes unexpectedly.

<p align="center">
  <img src=".github/assets/screenshots/editor.png" alt="Reeled Clip Editor with multi-track timeline, live preview canvas, transform properties, and export panel" width="900">
</p>

### Sharing
- **Discord-ready in two clicks**: Automatically compress clips to fit 20 MB, 50 MB (Nitro Basic), or any custom size limit, or send them in original quality.
- **Share just the best part**: If you set an A-B loop in the player, you can share only that trimmed range.
- **Several clips at once**: Select up to 50 clips, share them with one set of options, and copy all the links together.
- **Flexible upload options**: Upload to Litterbox (temporary, 1 to 72 hours), Catbox (permanent), GoFile, PixelDrain (with your API key), or copy the compressed video straight to your clipboard.
- **Hardware-accelerated compression**: Uses your NVIDIA, AMD, or Intel GPU when available via FFmpeg (which Reeled can install automatically through winget).
- **Link history & web player**: Reeled keeps track of every shared link, its expiration time, and its compressed copy. Catbox and Litterbox uploads also include a clean browser player link.

<p align="center">
  <img src=".github/assets/screenshots/share.png" alt="Reeled Share dialog configured to compress a clip to 20 MB for Discord and upload to Litterbox" width="800">
</p>

### Moments & Bookmarks
- **Mark single points or ranges**: Press `B` while watching to save a timestamp or pick a start-to-end range right on the progress bar, with color labels and notes.
- **Timeline markers**: Saved moments show up as colored markers on the seek bar so you can jump straight back to any highlight.

<p align="center">
  <img src=".github/assets/screenshots/bookmarks.png" alt="Reeled Moments flyout and color-coded bookmark markers on the player timeline" width="800">
</p>

### AI Agents
- **Local MCP server**: Let an AI app that supports MCP find, tag, rename, move, trim, share, or delete clips for you. It's off by default, and Reeled asks before sharing or deleting unless you turn that off.

### Customization
- **Languages**: English, Ukrainian, and Polish.
- **Settings search**: Press `Ctrl+F` in Settings to jump straight to an option.
- **Themes & accent color**: Follow Windows, pick a preset, or choose any custom accent color.
- **Flexible layout**: Move the navigation bar to any window edge, hide sections you don't use, scale the interface from 80% to 175%, and drag-and-drop your own player toolbar layout.
- **On-screen display**: Customize the position, size, duration, and backdrop of playback notifications.

<p align="center">
  <img src=".github/assets/screenshots/settings.gif" alt="Scrolling through Reeled's Settings page with animated section navigation" width="800">
</p>

See [docs/shortcuts.md](docs/shortcuts.md) for the full list of keyboard and mouse shortcuts across the Player, Library, and Clip Editor.

## Tech Stack

- **UI Framework**: WinUI 3 (Windows App SDK) unpackaged
- **Runtime**: .NET 10 (`net10.0-windows10.0.26100.0`)
- **Architecture**: MVVM via `CommunityToolkit.Mvvm` with dependency injection
- **Video Player**: `LibVLCSharp.WinUI` and native VideoLAN LibVLC 3.0 (Direct3D11 SwapChainPanel)
- **Clip Editor**: Win2D (`Microsoft.Graphics.Win2D`) GPU compositor, Windows `AudioGraph` audio engine, and FFmpeg (`FFMpegCore`) for encoding and export
- **Thumbnails**: Windows Shell `StorageItemThumbnail` with persistent disk caching
- **Storage**: JSON storage for user settings, watched folders, clip metadata, and `.reeledproject` editor projects

## Getting Started

### Prerequisites
- Windows 10 (version 1809 or newer) or Windows 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (or newer)

### Build and Run

1. Clone the repository:
   ```bash
   git clone https://github.com/k25jura/Reeled.git
   cd Reeled
   ```

2. Build the solution:
   ```bash
   dotnet build
   ```

3. Run the application:
   ```bash
   dotnet run --project Reeled\Reeled.csproj
   ```

## Feedback & Contributing

Found a bug or have an idea? Use **Send feedback** in the app (sidebar or Settings › About): it opens a pre-filled [GitHub issue form](https://github.com/k25jura/Reeled/issues/new/choose) with your version and diagnostics.
See [CONTRIBUTING.md](CONTRIBUTING.md) to build Reeled and send changes, and [SECURITY.md](SECURITY.md) to report security issues privately.

## License

This project is licensed under the GPL-3.0 license. See the [LICENSE](LICENSE) file for details.
