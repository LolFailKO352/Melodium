# 📋 Melodium – Changelog

All notable changes to **Melodium** are documented in this file. The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/), and this project adheres to [Semantic Versioning](https://semver.org/).

---
## [2.1.4] – 2026-12-29

### 🔒 Security & Privacy Hardening
- **Encrypted Session Storage**:
  - Upgraded local credential and session storage to use Windows per-user encryption (DPAPI), with automatic seamless migration for existing signed-in users.
- **Safer Auto-Updates**:
  - Strengthened the built-in updater with cryptographic package integrity checks, stricter trusted-source validation, and cleaner MSI update launching.
- **Local Network & Device Control Protection**:
  - Added user confirmation when pairing new devices over the local network, tightened access controls for Cast/DLNA media streaming, and improved validation across network discovery and remote commands.
- **General Privacy & Stability Improvements**:
  - Reduced unnecessary temporary diagnostic logging in release builds, tightened sign-in browser restrictions, and added stricter input and media validation throughout the app.

### 🛠️ Version & Installer Maintenance
- Bumped application version to **2.1.4** (`2.1.4.0`) across `Melodium.csproj`, `app.manifest`, WiX MSI installer (`Package.wxs`), `build-installer.ps1`, and `UpdateService`.

---
## [2.1.3] – 2026-12-28

### 🐛 Fix: Search Box Crash / Freeze When Clicking or Typing
- **Fixed application crash/freeze when clicking into or typing in the `SearchBox`** (`AutoSuggestBox`):
  - Added **15-second timeout on `HttpClient`** in `MelodiumService.cs` so YouTube Music Innertube API requests (`music/get_search_suggestions`) can no longer hang indefinitely when the server is unreachable or the network is slow.
  - Added a **linked `CancellationTokenSource` with its own 15-second timeout** in `GetSearchSuggestionsAsync()` — all network awaits now use this token, which cancels on either UI-side cancellation or timeout (whichever comes first).
  - Wrapped `MainThread.InvokeOnMainThreadAsync()` in `UpdateSearchSuggestionsAsync()` in `try-catch` so UI update exceptions no longer escape the search pipeline.
  - Added `try-catch` with detailed logging around `GetSearchSuggestionsAsync()` call and per-item result processing in `MainViewModel.cs`.
  - Replaced silent `catch { }` blocks in `SearchBox_TextChanged` and `SearchBox_GotFocus` with logging `catch (Exception ex)` so any remaining exceptions are visible in Debug output instead of being swallowed.
- **Fixed `System.ArgumentException` ("The parameter is incorrect. value") in `WinRT.Runtime.dll`** that fired on `Debugger.Break()` at `App.g.i.cs:69` when typing in the search box:
  - Added safe `ThumbnailImage` (`ImageSource?`) property to `SearchSuggestionModel` that validates `ThumbnailUrl` before creating a `BitmapImage`, returning `null` on invalid/empty URLs instead of throwing.
  - Changed XAML `Image Source` binding in `MainView.xaml` from `ThumbnailUrl` to `ThumbnailImage`.
- **Global exception hardening in `App.xaml.cs`**:
  - `UnhandledException` handler now sets `e.Handled = true` so the app no longer terminates on unhandled XAML exceptions.
  - Added `TaskScheduler.UnobservedTaskException` handler with `e.SetObserved()` to catch background Task exceptions (e.g. from `async void` event handlers).

### 🛠️ Version & Installer Maintenance
- Bumped application version to **2.1.3** (`2.1.3.0`) across `Melodium.csproj`, `app.manifest`, WiX MSI installer (`Package.wxs`), `build-installer.ps1`, and `UpdateService`.

---
## [2.1.2] – 2026-12-27

### 🔍 Search Autocomplete & Mouse Text Selection Fix
- **Live Search Suggestions (YouTube Music / Google Style)**:
  - Replaced automatic search-while-typing with a fast, responsive autocomplete dropdown (`music/get_search_suggestions` with Google/YouTube fallback) that suggests queries, search history, and direct songs, artists, albums, and playlists with thumbnails.
  - Full search now runs cleanly when pressing **Enter**, clicking the search icon, or selecting a suggestion; clicking a direct song/artist/album/playlist suggestion opens or plays it immediately.
  - Persists recent local search queries so previous searches appear right away when focusing an empty search bar.
- **Fixed Mouse Text Selection in Search Box**:
  - Configured `InputNonClientPointerSource` passthrough regions (`NonClientRegionKind.Passthrough`) for interactive controls inside the custom TitleBar (`SearchBox`, navigation buttons, account menu), properly scaled by `RasterizationScale` on resize and DPI changes.
  - Drag-selecting text, double-clicking words, and right-clicking Cut/Copy/Paste inside the search box now work seamlessly without triggering window dragging.

### 🕒 Cross-Device Listening History in User Profile
- **Prominent Multi-Source History Card**:
  - Upgraded the User Profile tab with a dedicated **Historie přehrávání (všechna zařízení)** card showing tracks played both inside Melodium and outside the app (mobile, web browser, Smart TV, Xbox, YouTube).
  - Added source switcher chips for **YouTube Music** (`FEmusic_history` with multi-page continuation & `FEmusic_listen_again` fallback), **YouTube** (`www.youtube.com` `FEhistory` watch history), and local **Melodium** playback history, complete with date/source badges, manual refresh, and full right-click actions including Share Link.

### 🛠️ Version & Installer Maintenance
- Bumped application version to **2.1.2** (`2.1.2.0`) across `Melodium.csproj`, `app.manifest`, WiX MSI installer (`Package.wxs`), `build-installer.ps1`, and `UpdateService`.

---
## [2.1.1] – 2026-12-23

### 🔗 Song Link Sharing in Context Menus
- **Right-Click Share Submenu Everywhere**:
  - Added a **Share** submenu to all song right-click menus across Home, Explore, Search, Library, Artist, Playlist, Profile History, Recap Top Songs, Fullscreen Queue, as well as the currently playing song in the bottom player bar and fullscreen album cover.
  - Supports one-click copying of both **YouTube Music** (`https://music.youtube.com/watch?v=...`) and standard **YouTube** (`https://youtu.be/...`) links directly to the clipboard (`Clipboard.Flush()` persists links after closing the app).
- **Clipboard Confirmation Toast**:
  - Added a sleek floating confirmation toast displaying the copied track title whenever a song link is copied.
- **Localization**:
  - Added English, Czech, and Slovak strings for all share menu items and clipboard notifications.

### 🛠️ Version & Installer Maintenance
- Bumped application version to **2.1.1** (`2.1.1.0`) across `Melodium.csproj`, `app.manifest`, WiX MSI installer (`Package.wxs`), `build-installer.ps1`, and `UpdateService`.

---
## [2.1.0] – 2026-12-22

### 🎬 Unified Fullscreen Player Redesign
- **Consistent Bottom Playback Controls**:
  - Redesigned the fullscreen player overlay so playback controls, timeline slider, Like/Dislike, Cast, and Volume stay docked in the exact same modern bottom player bar as the regular view.
  - Fullscreen now focuses cleanly on the enlarged album artwork on the left and the interactive **Queue / Lyrics** panel on the right, with clear labeled pill tabs and quick Queue & Lyrics toggle buttons directly in the bottom bar.

### 🖱️ Mouse Side Buttons & Full Navigation History
- **Back / Forward Navigation Stack**:
  - Upgraded view navigation from a single previous-view pointer to a full 50-step **Back / Forward** history stack that preserves visited artists, playlists, and search queries.
  - Added a **Forward** navigation button next to Back in the custom title bar along with keyboard shortcuts (`Alt + Left` / `Alt + Right`, `GoBack` / `GoForward`).
- **Native Mouse Side Button Support (`XButton1` / `XButton2`)**:
  - Added support for mouse side buttons across the entire XAML UI, custom title bar drag region, and driver-level `WM_APPCOMMAND` events (with double-trigger protection).
  - Added a **Mouse side buttons** setting allowing you to choose between **Navigation (Back / Forward)**, **Track control (Previous / Next track)**, or **Disabled**.

### 🔊 Precise 2% Mouse Wheel Volume Control
- **Windows-Style Volume Increments**:
  - Updated mouse wheel volume scrolling (over both the bottom volume controls and fullscreen album artwork) from 5% to **2%** per notch, matching native Windows sound settings.
  - Fixed floating-point percentage display rounding so volume labels always display exact integer values.

### 🛠️ Version & Installer Maintenance
- Bumped application version to **2.1.0** (`2.1.0.0`) across `Melodium.csproj`, `app.manifest`, WiX MSI installer (`Package.wxs`), `build-installer.ps1`, and `UpdateService`.

---
## [2.0.1] – 2026-12-08

### 📱 Phone Remote Control (YouTube Lounge) Fixes
- **Instant Track Switching from Phone**:
  - Fixed a cross-thread crash (`0x8001010E / RPC_E_WRONG_THREAD`) in `HandleLoungeRemoteCommandAsync` that previously prevented immediate track changes from the mobile YouTube Music app until the current track ended.
  - Switching tracks from your phone now starts immediately without waiting for network metadata lookup; track title/artist and queue entries enrich seamlessly in the background without resetting playback position.
  - Added full `updatePlaylist` handling and synced `listId`, `currentIndex`, and live track duration back to the phone in `nowPlaying`.

### ⚡ Performance & Responsiveness Overhaul
- **Non-Blocking App Startup**:
  - Home recommendations and Library now load immediately from saved session cookies instead of waiting for background WebView2 cookie validation/refresh (eliminating up to ~50s startup delays).
- **Faster Track Transitions & Shared Prefetch**:
  - In-flight download sharing (`WindowsAudioService`) joins an already-running next-track prefetch instead of cancelling and restarting from 0%.
  - Deduplicated concurrent stream URL resolution (`MelodiumService`), warmed up the stream resolver on startup, expanded prefetch to the next 2 tracks (`350 ms` delay), and moved MP4-to-AAC demuxing off the UI context.
- **Smoother WinUI 3 Rendering**:
  - Throttled playback position UI updates to 240 ms with integer-second string caching, avoided redundant `PropertyChanged` updates across queue items, and moved diagnostic log writes off the UI thread.

---
## [2.0.0] – 2026-12-08

### 📺 Google Cast, Xbox, Smart TV & Phone Remote Control
- **Google Cast Sender (Chromecast, Android TV, Google TV & Nest / Home Speakers)**:
  - Implemented a pure .NET 10 Google CastV2 client (`mDNS _googlecast._tcp.local` discovery + TLS port 8009 Protobuf framing) with automatic transport mode selection and manual IP fallback.
  - **TV / Chromecast (YouTube MDX)**: Automatically launches YouTube Music / YouTube on Cast TVs and syncs full playback queues, play/pause, seek, next/previous, and volume.
  - **Google Nest / Home Smart Speakers (Audio Cast)**: Streams audio through an embedded local LAN HTTP/1.1 media server (`LocalCastMediaServer`) with full `HTTP 206 Partial Content` byte-range support and track metadata/artwork.
- **Xbox, PlayStation, Smart TV & DLNA Support**:
  - **DLNA / UPnP MediaRenderer (`AVTransport:1` + `RenderingControl:1`)**: Automatically discovers Xbox One / Xbox Series X|S, Smart TVs, AV receivers, and DLNA background audio apps (*AirReceiver*, *DLNA Receiver*, *Kodi*) via SSDP and streams audio directly with DIDL-Lite metadata, seek, volume, and automatic next-track progression.
  - **DIAL YouTube Discovery**: Automatically discovers and launches YouTube on Xbox, PlayStation, and Smart TVs over the local network via SSDP `dial:1`.
  - **12-Digit TV Code Pairing**: Directly link Melodium to Xbox or any Smart TV via *YouTube → Settings → Link with TV code* and save paired targets persistently (`SavedLoungeTargetsV1`) for one-click reconnection.
- **Control Melodium from Phone (YouTube Lounge Receiver)**:
  - Runs dual concurrent YouTube Lounge sessions for **YouTube Music (`theme=m`)** and **YouTube (`theme=cl`)** using official `app=lb-v4`, `device_id`, `qr=1`, and `TVHTML5` `deviceInfo` metadata.
  - Supports both **12-digit TV code pairing** (with a dedicated YouTube Music / YouTube selector in the Cast flyout and Settings) and automatic local Wi-Fi **SSDP / DIAL** discovery (`register_pairing_code`).
  - Full real-time remote control of playback, queue (`setPlaylist`, `addVideo`, `removeVideo`, `clearPlaylist`), seek, and volume directly from your phone.

### 📊 Google Recap, Watchtime Telemetry & Cross-Device Continuity
- **Official YouTube Music Watchtime & History Telemetry**:
  - Reports playback and watchtime pings (`videostatsPlaybackUrl` & `videostatsWatchtimeUrl` via `/youtubei/v1/player`) to your Google account so tracks played in Melodium count toward your official **YouTube Music Recap**, listening history, and personalized recommendations.
  - Includes a toggle in Settings to enable or disable Google telemetry at any time.
- **Built-in Melodium Recap Dashboard**:
  - Local listening statistics tracker (`RecapStatsService`) displaying total listening minutes, top artists, and top tracks filterable by **Week**, **Month**, **Year**, and **All-Time**.
- **Bidirectional Cross-Device Continuity**:
  - Periodically checks recent account playback from other devices (when idle) to offer one-click resume, while syncing Melodium's playback back to YouTube Music history so you can continue listening on your phone.

### 🎧 Native Windows Media Integration (SMTC & Bluetooth Headphones)
- **Windows System Media Transport Controls (SMTC)**:
  - Full integration with the Windows 11 Notification Center media card and Lock Screen playback widget, including high-resolution album cover artwork (`InMemoryRandomAccessStream`), live timeline progress, and interactive seeking.
  - Native support for hardware keyboard media keys, Bluetooth headphone controls (Play, Pause, Next, Previous), shuffle, and repeat toggles.

### 🔐 Persistent Google Login
- **Automatic Session Survival & Silent Cookie Refresh**:
  - Dedicated `WebViewAuthService` with a persistent WebView2 profile silently refreshes Google/YouTube Music session cookies in the background so your login stays active across full app restarts and minimize-to-tray sessions without needing to re-sign in.
  - Fixed multi-header `Set-Cookie` parsing and UI-thread WebView2 initialization stability.

### 👤 Artist, Album, Playlist & User Profile Pages
- **Complete Artist Pages**: Fixed loading of artist details, top songs, albums, singles, subscriber counts, and Play/Shuffle All actions.
- **Album & Playlist Detail Views**: Restored reliable loading for standard playlists, YouTube `RD...` mixes, and modern Innertube continuation responses.
- **User Profile Page**: Added a dedicated user profile view displaying Google account details, channel info, Recap overview, and quick library navigation.

### 🔄 Home Screen Refresh & Navigation Polish
- **Dedicated Arrow-Only Carousel Navigation (`HorizontalCarousel`)**:
  - Replaced nested horizontal `ScrollViewer` rows with a custom `HorizontalCarousel` control that completely eliminates mouse-wheel hijacking. Rolling the mouse wheel over song rows smoothly scrolls the entire Home page vertically, while horizontal browsing uses the `<` and `>` Fluent arrow buttons.
- **Home Screen Reload Experience**:
  - Added an elegant circular reload button (`&#xE72C;`) integrated directly into the Quick Mood Filter bar with Fluent hover glow and a smooth 360° rotation animation on click, plus a global TitleBar reload button, **F5** shortcut, and active Home tile click-to-refresh.

### 🛠️ Version & Installer Maintenance
- Synchronized application version to **2.0.0** (`2.0.0.0`) across `Melodium.csproj`, `app.manifest`, WiX MSI installer (`Package.wxs`), `build-installer.ps1`, `UpdateService`, and UI metadata.

---

## [1.9.0] – 2026-10-22

### 📚 Library Synchronization & Complete Content Loading
- **Auto-Refresh on Track Interactions**:
  - The library now automatically synchronizes in the background whenever you interact with songs (liking or unliking a track, disliking, adding a song to a playlist, creating a new playlist, or removing songs from a playlist).
  - Fast, immediate local UI feedback combined with silent background server re-sync (`RefreshLibrarySilentlyAsync`) ensures your library tabs (Playlists, Liked Songs, Albums, Artists) are always up to date.
- **Full Library Loading via Continuation Tokens**:
  - Resolved an issue where YouTube Music accounts with large collections were truncated to only the first 25–100 items.
  - Implemented full Innertube continuation token pagination across playlists, liked tracks (`VLLM`), saved albums (`FEmusic_liked_albums`), and subscribed artists (`FEmusic_library_corpus_artists`), retrieving complete libraries without item loss.
- **Manual Refresh Button**:
  - Added a dedicated refresh button in the Library header to allow instant on-demand synchronization at any time.

### 🎨 Scrollbar-Free Navigation & Overflow Arrows (Home Screen)
- **Scrollbar-Free Clean Design**:
  - Removed clunky horizontal scrollbars from the home screen (`Quick Mood Pills` and dynamic music sections) for a clean, modern interface.
- **Overflow Navigation Arrows**:
  - Added dedicated navigation arrow buttons (`<` and `>`) styled to Windows 11 Fluent guidelines that automatically appear whenever content overflows the viewport and gracefully disable when reaching either end.
  - Fluid animated horizontal card and mood pill pagination aligned to card boundaries.
- **Reliable Smooth Page Scrolling**:
  - Fixed an issue where vertical page scrolling would occasionally hitch, freeze, or get stuck when hovering over horizontal rows. Normal mouse wheel scrolling now smoothly navigates the home page without interruption, while horizontal scrolling is handled via arrows and Shift + Wheel.

### 🔊 Audio & Volume Control
- **Master Volume Attenuation (-30%)**:
  - Balanced audio output levels across the entire application by scaling master gain down by 30% (factor 0.70x). This eliminates excessively loud, unattenuated playback and ensures comfortable listening across all volume levels (from low levels up to 100%).
- **Volume Slider Percentage Tooltips**:
  - The thumb tooltip displayed when dragging or adjusting the volume slider in both the bottom player bar and the fullscreen overlay now presents the volume as an exact percentage (e.g. `75 %`) instead of raw decimals.
- **Mouse Wheel Volume Scrolling**:
  - Added intuitive volume adjustment by rolling the mouse wheel over the bottom player volume slider or mute button.
  - Fullscreen player support: adjust volume with the mouse wheel directly over the fullscreen volume slider, mute button, or anywhere across the large album artwork.
  - Precise volume increments per wheel notch with smooth clamping between 0% and 100%.
  - **Fullscreen Volume OSD**: Scrolling over the album art or controls displays a sleek on-screen volume pill indicating the current percentage and mute state, which automatically fades out after adjustment.

---

## [1.8.0] – 2026-10-22

### 🎮 Discord Rich Presence
- **Dynamic Track Status & Track Elapsed Timer**:
  - Live Discord profile status now displays the currently playing track title, artist name, and synchronized elapsed track timer (`🎮 MM:SS`).
  - Renders high-resolution album cover artwork directly in the Discord status activity card.
  - **Player State & Session Restoration Mirroring**: Identically reflects the player's active state into Discord RPC — including restored songs from previous sessions starting fresh at `0:00`, total duration, and clean formatting without character encoding issues.
  - **Auto-Reconnect**: Seamlessly detects and connects to Discord even if Discord is launched after Melodium.

### 🛡️ Desktop & System Integration
- **Single-Instance Application**:
  - Melodium now runs strictly as a single instance across the entire system. Attempting to launch a second instance automatically restores and brings the existing instance (even if hidden in the tray or minimized) to the foreground with active focus.

### 🎨 Fluent Transitions & Animations
- **Natural Deceleration Transitions (`CircleEase.EaseOut`)**:
  - Upgraded carousel transitions with hardware-accelerated circular deceleration curves for instantaneous response and velvety smooth stops.
  - Smooth slide and crossfade animations for Homepage Hero Spotlight carousel, Trending Songs, and Trending Albums pagination.
  - Fluid open and close transitions for the fullscreen player overlay.

### 🚀 Update Experience & Changelog
- **Scrollable Changelog / Release Notes**:
  - When an update with extensive release notes is available, the changelog is now displayed inside a smoothly scrollable `ScrollViewer` container.
  - Users can easily scroll through long release notes both in the Settings view and directly within the top update notification banner (InfoBar).
  - Enabled text selection (`IsTextSelectionEnabled`) to easily copy text or open links from the release notes.
- **Update Preview in Notification Banner**:
  - The top update notification InfoBar now includes an instant preview of the changelog for the incoming version without having to open an external browser.

### 🛠️ Improvements & Adjustments
- **Microsoft Store Fluent Left Navigation Rail**:
  - Implemented authentic Microsoft Store navigation rail with vertical icon + centered label layout.
  - Dedicated Home tile at the top with left accent indicator and rounded fluent card background when active.
  - Explore (Apps style), What's New, Settings, and Library (bottom-docked) with fluent hover and active states.
  - Unified user account profile into the header avatar menu, removing duplication.
- Bumped project version to 1.8.0 across application manifests, WiX installer, and build metadata.

---

## [1.7.0] – 2026-10-05

### 🎧 Session Persistence & Cross-Device Resume
- **Automatic Session Restore**:
  - The app automatically saves the last playing track, position in seconds, and full active queue (including queue index) when closing, quitting, or minimizing to the tray.
  - On restart, the bottom playback bar and queue visually restore immediately to where you left off (without unprompted loud audio playback).
  - Pressing the *Play* button resumes playback seamlessly from the saved position.
- **Cross-Device Playback Resume (from YouTube Music account)**:
  - Similar to the official YouTube Music mobile app and web client, Melodium checks playback history from your Google/YouTube account upon login.
  - If you recently listened to music on a phone or another PC, the home screen displays an elegant Fluent banner showing track thumbnail, title, artist, and a *Resume* button to continue listening with one click.
  - The banner can be dismissed at any time via the close button.

### 🎨 Microsoft Store Fluent UI Home Screen
- **Hero Spotlight Carousel**:
  - Large interactive card featuring dynamic gradient backgrounds, category badges (*Featured*, *Ad-free*), track title, and a *Play Now* button.
  - Smoothly animated pill indicators and `<` / `>` arrow buttons to browse highlighted albums and tracks.
- **Dual Side-by-Side Sections**:
  - Left panel: *Popular Tracks* (quick ranked track list with direct playback).
  - Right panel: *Curated Picks* (compact grid of playlist and radio cards with rich artwork).
- **Microsoft Store-Style Header & Search**:
  - Centered header search bar with keyboard shortcut (Ctrl+E).
  - Profile avatar in the top-right corner providing direct access to account management and library.
  - Enhanced section headers with clickable `>` navigation arrows and mood/genre chips.

### ⚡ Core & Stability Optimizations
- Secure local persistence for player session directly in `LocalApplicationData` settings.
- New API for fetching account history via the Innertube `FEmusic_history` endpoint.

---

## [1.6.0] – 2026-09-20

### ✨ New Features
- **Karaoke Lyrics**:
  - Real-time synchronized lyrics with smooth auto-scrolling synced to the playback timestamp.
  - Multi-provider integration (LRCLIB, Musixmatch, YouTube timed lyrics).
- **System Tray & Background Mode**:
  - Background execution with Windows notification area (systray) icon.
  - Tray context menu with quick playback controls (*Play / Pause*, *Show / Hide*, *Exit*).
  - Setting option to toggle minimize/close to system tray.
- **Discord Rich Presence**:
  - Displays current track, artist, album, and elapsed time in Discord profile status.
- **Automatic Update Checker & Downloader**:
  - Built-in GitHub Releases updater to automatically discover new releases.
  - Direct download and installer launch straight from the application settings.
- **Advanced Localization**:
  - Runtime language switching with preference persistence and dynamic dictionary loading.

### 🛠️ Audio & Performance
- Hybrid audio engine with instant disk caching for 0ms latency on repeated plays.
- Intelligent background prefetching for the next track in the queue.
- Infinite Radio (Autoplay) when reaching the end of the active queue.

