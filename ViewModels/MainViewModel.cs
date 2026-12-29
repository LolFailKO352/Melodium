using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Melodium.Models;
using Melodium.Services;
using System.Globalization;
using System.Diagnostics;
using System.Text.Json;

namespace Melodium.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly MelodiumService _ytService;
    private readonly IAudioService _audioService;
    private readonly TranslationService _translationService;
    private readonly UpdateService _updateService;
    private readonly WebViewAuthService _webViewAuthService;
    private readonly PlaybackTelemetryService _telemetryService;
    private readonly RecapStatsService _recapStatsService;
    private readonly GoogleCastService _castService;
    private readonly YouTubeLoungeReceiverService _loungeReceiver;
    private DateTime _lastCastVolumeSendUtc = DateTime.MinValue;
    private DateTime _lastSessionCheckUtc = DateTime.MinValue;
    private string? _lastMelodiumReportedVideoId;
    private string? _dismissedCrossDeviceVideoId;
    private System.Threading.Timer? _continuityPollTimer;
    private UpdateCheckResult? _lastUpdateResult;
    private System.Threading.CancellationTokenSource? _updateDownloadCts;
    private System.Threading.CancellationTokenSource? _downloadCts;
    private System.Threading.CancellationTokenSource? _prefetchCts;
    private System.Threading.CancellationTokenSource? _loungeEnrichCts;
    private int _lastPositionTextSec = -1;
    private int _lastDurationTextSec = -1;
    private readonly List<SongModel> _originalQueue = new();

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    public ObservableCollection<SearchSuggestionModel> SearchSuggestions { get; } = new();
    private readonly List<string> _recentSearchQueries = new();
    private const int MaxRecentSearches = 10;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; } = "Připraveno. Zvol sekci a hraj.";

    // Navigace a přihlášení
    [ObservableProperty]
    public partial string CurrentView { get; set; } = "Home"; // Home, Search, Library, Login

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotLoggedIn))]
    [NotifyPropertyChangedFor(nameof(UserAccountTooltip))]
    [NotifyPropertyChangedFor(nameof(ShowDefaultUserAvatar))]
    public partial bool IsLoggedIn { get; set; }

    public bool IsNotLoggedIn => !IsLoggedIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UserAccountTooltip))]
    public partial string UserProfileName { get; set; } = "Nepřihlášen";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUserAvatar))]
    [NotifyPropertyChangedFor(nameof(ShowDefaultUserAvatar))]
    public partial string? UserAvatarUrl { get; set; }

    public bool HasUserAvatar => IsLoggedIn && !string.IsNullOrWhiteSpace(UserAvatarUrl);
    public bool ShowDefaultUserAvatar => IsLoggedIn && string.IsNullOrWhiteSpace(UserAvatarUrl);

    [ObservableProperty]
    public partial UserProfileModel UserProfile { get; set; } = new();

    [ObservableProperty]
    public partial bool IsProfileLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProfileHistoryEmptyState))]
    public partial bool HasProfileHistory { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProfileHistoryEmptyState))]
    public partial bool IsProfileHistoryLoading { get; set; }

    public bool ShowProfileHistoryEmptyState => !HasProfileHistory && !IsProfileHistoryLoading;

    [ObservableProperty]
    public partial string SelectedProfileHistorySource { get; set; } = "YouTubeMusic"; // YouTubeMusic, YouTube, Local

    [ObservableProperty]
    public partial string ProfileHistorySubtitle { get; set; } = "Skladby přehrávané v Melodiu i mimo aplikaci (mobil, web, TV, YouTube)";

    [ObservableProperty]
    public partial string ProfileHistoryEmptyMessage { get; set; } = "Zatím nebyla nalezena žádná historie přehrávání.";

    private List<SongModel>? _cachedYtmHistory;
    private List<SongModel>? _cachedYoutubeHistory;

    [ObservableProperty]
    public partial bool HasProfilePlaylists { get; set; }

    [ObservableProperty]
    public partial bool HasProfileRecapPlaylists { get; set; }

    public string UserAccountTooltip => IsLoggedIn
        ? $"Přihlášen jako: {UserProfileName} (kliknutím otevřete profil)"
        : "Nepřihlášen (kliknutím se přihlásíte)";

    // --- Lokalizace ---
    public ObservableCollection<CultureInfo> Languages { get; } = new();

    [ObservableProperty]
    public partial CultureInfo? SelectedLanguage { get; set; }

    partial void OnSelectedLanguageChanged(CultureInfo? value)
    {
        if (value != null)
        {
            Preferences.Default.Set("AppLanguage", value.Name);
            _ = UpdateLocalizedStringsAsync(value);
            LanguageChanged?.Invoke(this, value);
        }
    }
    
    public static event EventHandler<CultureInfo>? LanguageChanged;

    [ObservableProperty] public partial string TextHome { get; set; } = "Home";
    [ObservableProperty] public partial string TextExplore { get; set; } = "Explore 🎶";
    [ObservableProperty] public partial string TextSearch { get; set; } = "Search";
    [ObservableProperty] public partial string TextLibrary { get; set; } = "Library";
    [ObservableProperty] public partial string TextQueue { get; set; } = "Queue";
    [ObservableProperty] public partial string TextAccount { get; set; } = "Account";
    [ObservableProperty] public partial string TextLogout { get; set; } = "Log out";
    [ObservableProperty] public partial string TextLogin { get; set; } = "Log in";
    [ObservableProperty] public partial string TextSettings { get; set; } = "Settings";
    [ObservableProperty] public partial string TextLanguageSelection { get; set; } = "Language Selection";
    
    [ObservableProperty] public partial bool IsDiscordRpcEnabled { get; set; }
    [ObservableProperty] public partial string TextEnableDiscordRpc { get; set; } = "Display activity on Discord";

    partial void OnIsDiscordRpcEnabledChanged(bool value)
    {
        Preferences.Default.Set("IsDiscordRpcEnabled", value);
        _discordRpcService?.HandleSettingsChanged();
    }

    [ObservableProperty] public partial bool IsCloseToTrayEnabled { get; set; } = false;
    [ObservableProperty] public partial string TextCloseToTray { get; set; } = "Minimize to system tray";
    [ObservableProperty] public partial string TextCloseToTrayDesc { get; set; } = "When closing the window, keep Melodium running in the notification area.";

    partial void OnIsCloseToTrayEnabledChanged(bool value)
    {
        Preferences.Default.Set("IsCloseToTrayEnabled", value);
    }

    // 0 = Navigace (Zpět / Vpřed), 1 = Přepínání skladeb (Předchozí / Další), 2 = Vypnuto
    [ObservableProperty] public partial int MouseSideButtonMode { get; set; } = 0;
    [ObservableProperty] public partial string TextForward { get; set; } = "Forward";
    [ObservableProperty] public partial string TextMouseSideButtons { get; set; } = "Mouse side buttons";
    [ObservableProperty] public partial string TextMouseSideButtonsDesc { get; set; } = "Choose what the mouse Back and Forward side buttons do inside Melodium.";
    [ObservableProperty] public partial string TextMouseSideButtonsNavigation { get; set; } = "Navigation (Back / Forward)";
    [ObservableProperty] public partial string TextMouseSideButtonsPlayback { get; set; } = "Track control (Previous / Next track)";
    [ObservableProperty] public partial string TextMouseSideButtonsDisabled { get; set; } = "Disabled";

    partial void OnMouseSideButtonModeChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 2);
        if (clamped != value)
        {
            MouseSideButtonMode = clamped;
            return;
        }
        Preferences.Default.Set("MouseSideButtonMode", clamped);
    }

    [ObservableProperty] public partial bool IsGoogleTelemetryEnabled { get; set; } = true;
    [ObservableProperty] public partial string GoogleTelemetryStatusText { get; set; } = "Google Recap & Historie: Aktivní";

    partial void OnIsGoogleTelemetryEnabledChanged(bool value)
    {
        Preferences.Default.Set("IsGoogleTelemetryEnabled", value);
        if (_telemetryService != null)
        {
            _telemetryService.IsEnabled = value;
        }
        UpdateGoogleTelemetryStatusText();
    }

    [ObservableProperty] public partial string SelectedRecapPeriod { get; set; } = "Month";
    [ObservableProperty] public partial RecapSummaryModel LocalRecap { get; set; } = new();
    public ObservableCollection<RecapArtistStat> RecapTopArtists { get; } = new();
    public ObservableCollection<RecapSongStat> RecapTopSongs { get; } = new();
    [ObservableProperty] public partial bool HasLocalRecapData { get; set; }
    [ObservableProperty] public partial bool HasRecapTopArtists { get; set; }
    [ObservableProperty] public partial bool HasRecapTopSongs { get; set; }

    // --- Google Cast & YouTube Lounge Receiver (ovládání z telefonu) ---
    public ObservableCollection<CastDeviceModel> CastDevices { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CastButtonTooltip))]
    public partial bool IsCasting { get; set; }

    [ObservableProperty]
    public partial bool IsCastScanning { get; set; }

    [ObservableProperty]
    public partial bool HasCastDevices { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CastButtonTooltip))]
    public partial string? ConnectedCastDeviceName { get; set; }

    [ObservableProperty]
    public partial string CastStatusMessage { get; set; } = "Klikněte na Hledat (Cast / Xbox DLNA / TV DIAL) nebo zadejte TV kód z Xboxu.";

    [ObservableProperty]
    public partial int CastTransportModeIndex { get; set; } = 0; // 0 = Auto, 1 = YouTube MDX, 2 = Audio Cast

    [ObservableProperty]
    public partial string ManualCastIp { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string XboxTvCodeInput { get; set; } = string.Empty;

    public string CastButtonTooltip => IsCasting
        ? $"Odesílá se na: {ConnectedCastDeviceName}"
        : "Odeslat na Cast / Xbox / TV / DLNA & ovládání z telefonu";

    [ObservableProperty]
    public partial bool IsLoungeReceiverEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoungePairingHintText))]
    public partial int LoungePairingTargetIndex { get; set; } = 0; // 0 = YouTube Music (theme=m), 1 = YouTube (theme=cl)

    public string LoungePairingHintText => LoungePairingTargetIndex == 1
        ? "V mobilní aplikaci YouTube klepni na Cast → Propojit pomocí kódu TV a zadej tento kód."
        : "V mobilní aplikaci YouTube Music klepni na Cast → Propojit pomocí kódu TV a zadej tento kód.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoungePairingCode))]
    public partial string? LoungePairingCode { get; set; }

    public bool HasLoungePairingCode => !string.IsNullOrWhiteSpace(LoungePairingCode);

    [ObservableProperty]
    public partial string LoungeStatusText { get; set; } = "Vypnuto";

    partial void OnLoungePairingTargetIndexChanged(int value)
    {
        if (_loungeReceiver == null) return;
        _loungeReceiver.SelectedPairingTarget = value == 1
            ? LoungePairingTarget.YouTube
            : LoungePairingTarget.YouTubeMusic;
        SyncLoungeStateToUi();
    }

    partial void OnIsLoungeReceiverEnabledChanged(bool value)
    {
        Preferences.Default.Set("IsLoungeReceiverEnabled", value);
        if (_loungeReceiver == null) return;

        if (value)
        {
            _ = Task.Run(async () =>
            {
                await _loungeReceiver.StartAsync();
                SyncLoungeStateToUi();
            });
        }
        else
        {
            _loungeReceiver.Stop();
            SyncLoungeStateToUi();
        }
    }

    [ObservableProperty] public partial string TextExitApp { get; set; } = "Exit Application";
    [ObservableProperty] public partial string TextExitAppDesc { get; set; } = "Completely exits Melodium and frees all background processes.";
    [ObservableProperty] public partial string TextExitButton { get; set; } = "Exit application";

    // --- Aktualizace aplikace ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppVersionDisplay))]
    public partial string CurrentAppVersion { get; set; } = "2.1.4";

    public string AppVersionDisplay => $"Version {CurrentAppVersion} (Windows App SDK)";

    [ObservableProperty] public partial string LatestAppVersion { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartUpdateCheck))]
    public partial bool IsUpdateCheckInProgress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartUpdateCheck))]
    [NotifyPropertyChangedFor(nameof(CanStartDownload))]
    public partial bool IsUpdateDownloading { get; set; }

    public bool CanStartUpdateCheck => !IsUpdateCheckInProgress && !IsUpdateDownloading;
    public bool CanStartDownload => !IsUpdateDownloading;

    [ObservableProperty] public partial double UpdateDownloadProgress { get; set; }
    [ObservableProperty] public partial string UpdateDownloadProgressText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsUpdateAvailable { get; set; }
    [ObservableProperty] public partial bool IsUpToDate { get; set; }
    [ObservableProperty] public partial bool HasUpdateError { get; set; }
    [ObservableProperty] public partial string UpdateStatusMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial string UpdateReleaseNotes { get; set; } = string.Empty;
    [ObservableProperty] public partial string UpdateReleaseUrl { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsUpdateNotificationOpen { get; set; }
    [ObservableProperty] public partial string UpdateNotificationTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string UpdateNotificationMessage { get; set; } = string.Empty;

    [ObservableProperty] public partial string TextUpdateSettings { get; set; } = "Application Updates";
    [ObservableProperty] public partial string TextCheckForUpdates { get; set; } = "Check for updates";
    [ObservableProperty] public partial string TextCheckForUpdatesDesc { get; set; } = "Checks for the latest Melodium release on GitHub.";
    [ObservableProperty] public partial string TextCheckingForUpdates { get; set; } = "Checking for updates...";
    [ObservableProperty] public partial string TextAppUpToDate { get; set; } = "Melodium is up to date.";
    [ObservableProperty] public partial string TextUpdateAvailable { get; set; } = "A new update is available!";
    [ObservableProperty] public partial string TextDownloadAndInstall { get; set; } = "Download and update";
    [ObservableProperty] public partial string TextDownloadAndInstallDesc { get; set; } = "Downloads and launches the update installer.";
    [ObservableProperty] public partial string TextDownloadingUpdate { get; set; } = "Downloading update...";
    [ObservableProperty] public partial string TextCurrentVersionLabel { get; set; } = "Installed version:";
    [ObservableProperty] public partial string TextLatestVersionLabel { get; set; } = "Latest version on GitHub:";
    [ObservableProperty] public partial string TextChangelogLabel { get; set; } = "Changelog:";
    [ObservableProperty] public partial string TextOpenOnGitHub { get; set; } = "View on GitHub";
    
    [ObservableProperty] public partial string TextSearchPlaceholder { get; set; } = "Search songs, artists, albums...";
    [ObservableProperty] public partial string TextLanguageDescription { get; set; } = "Select your preferred language. All world languages are supported.";
    [ObservableProperty] public partial string TextResumeFromOtherDevice { get; set; } = "Resume from another device";
    [ObservableProperty] public partial string TextResumeAction { get; set; } = "Resume";
    [ObservableProperty] public partial string TextHeroSubtitle { get; set; } = "Listen to music without limits and without ads";
    [ObservableProperty] public partial string TextStartListening { get; set; } = "Start listening";
    [ObservableProperty] public partial string TextRecommendedMusic { get; set; } = "Recommended music >";
    [ObservableProperty] public partial string TextLoadingRecommendations { get; set; } = "Loading recommendations...";
    [ObservableProperty] public partial string TextPersonalizedSongs { get; set; } = "Recommended tracks just for you";
    [ObservableProperty] public partial string TextLockedLibrary { get; set; } = "Locked Library";
    [ObservableProperty] public partial string TextLockedLibraryDesc { get; set; } = "To view your songs, playlists, and albums from Melodium, please log in.";
    [ObservableProperty] public partial string TextGoToLogin { get; set; } = "Go to login";
    [ObservableProperty] public partial string TextMusic { get; set; } = "Music";
    [ObservableProperty] public partial string TextLikedSongs { get; set; } = "Liked Songs";
    [ObservableProperty] public partial string TextSongs { get; set; } = "Songs";
    [ObservableProperty] public partial string TextPlaylists { get; set; } = "Playlists";
    [ObservableProperty] public partial string TextAlbums { get; set; } = "Albums";
    [ObservableProperty] public partial string TextArtists { get; set; } = "Artists";
    [ObservableProperty] public partial string TextAddFolder { get; set; } = "Add folder";
    [ObservableProperty] public partial string TextShuffleAndPlay { get; set; } = "Shuffle & Play";
    [ObservableProperty] public partial string TextSortBy { get; set; } = "Sort by: Title";
    [ObservableProperty] public partial string TextUnknownGenre { get; set; } = "Unknown genre";
    [ObservableProperty] public partial string TextPlay { get; set; } = "Play";
    [ObservableProperty] public partial string TextPlayAll { get; set; } = "Play all";
    [ObservableProperty] public partial string TextLoginInstructions { get; set; } = "Login Instructions";
    [ObservableProperty] public partial string TextLoginInstruction1 { get; set; } = "1. Sign in to your Google / YouTube account in the window below.";
    [ObservableProperty] public partial string TextLoginInstruction2 { get; set; } = "2. Once signed in, Melodium will automatically connect and load your personal library.";
    [ObservableProperty] public partial string TextPlaybackQueue { get; set; } = "Playback Queue";
    [ObservableProperty] public partial string TextClearQueue { get; set; } = "Clear queue";
    [ObservableProperty] public partial string TextEmptyQueue { get; set; } = "Queue is empty";
    [ObservableProperty] public partial string TextEmptyQueueDesc { get; set; } = "Find some songs and start listening.";
    [ObservableProperty] public partial string TextRemoveFromQueue { get; set; } = "Remove from queue";
    [ObservableProperty] public partial string TextSongsCountLabel { get; set; } = "Songs:";
    [ObservableProperty] public partial string TextReleaseYearLabel { get; set; } = "Year:";
    [ObservableProperty] public partial string TextSubscribersLabel { get; set; } = "Subscribers:";
    [ObservableProperty] public partial string TextSongsInQueueLabel { get; set; } = "Songs in queue:";
    [ObservableProperty] public partial string TextStatusReady { get; set; } = "Ready. Select music and enjoy.";
    [ObservableProperty] public partial string TextStatusLibraryEmpty { get; set; } = "Library is empty, playing recommendations...";
    [ObservableProperty] public partial string TextStatusShuffleFailed { get; set; } = "Cannot shuffle - no songs available.";
    [ObservableProperty] public partial string TextStatusLibraryLoaded { get; set; } = "Your library and recommendations were loaded.";

    [ObservableProperty] public partial string TextStartMix { get; set; } = "Start radio";
    [ObservableProperty] public partial string TextPlayNext { get; set; } = "Play next";
    [ObservableProperty] public partial string TextAddToQueue { get; set; } = "Add to queue";
    [ObservableProperty] public partial string TextSaveToPlaylist { get; set; } = "Add to playlist";
    [ObservableProperty] public partial string TextGoToAlbum { get; set; } = "Go to album";
    [ObservableProperty] public partial string TextGoToArtist { get; set; } = "Go to artist";
    [ObservableProperty] public partial string TextShare { get; set; } = "Share";
    [ObservableProperty] public partial string TextShuffle { get; set; } = "Shuffle";

    [ObservableProperty] public partial string TextDiscoverNewMusic { get; set; } = "Discover new music";
    [ObservableProperty] public partial string TextDiscoverSubtitle { get; set; } = "Latest hits, global charts, and playlists for every mood.";
    [ObservableProperty] public partial string TextPlayCharts { get; set; } = "Play charts 🎶";
    [ObservableProperty] public partial string TextShuffleCharts { get; set; } = "Shuffle charts 🔀";
    [ObservableProperty] public partial string TextMoodsAndGenres { get; set; } = "Moods & Genres";
    [ObservableProperty] public partial string TextChartsAndTrends { get; set; } = "Charts & Trends 🎶";
    [ObservableProperty] public partial string TextRefresh { get; set; } = "Refresh";
    [ObservableProperty] public partial string TextSearchResults { get; set; } = "Search results";
    [ObservableProperty] public partial string TextBackToHome { get; set; } = "Back to home";

    [ObservableProperty] public partial string TextFilterAll { get; set; } = "All";
    [ObservableProperty] public partial string TextFilterRelax { get; set; } = "Relax";
    [ObservableProperty] public partial string TextFilterEnergy { get; set; } = "Energy";
    [ObservableProperty] public partial string TextFilterWorkout { get; set; } = "Workout";
    [ObservableProperty] public partial string TextFilterFocus { get; set; } = "Focus";
    [ObservableProperty] public partial string TextAddSongToPlaylist { get; set; } = "Add song to playlist";
    [ObservableProperty] public partial string TextAddSong { get; set; } = "Add song";
    [ObservableProperty] public partial string TextNoResults { get; set; } = "No results found";
    [ObservableProperty] public partial string TextNoResultsDesc { get; set; } = "Try searching for a different artist, song title, or album.";
    [ObservableProperty] public partial string TextOpenFullPage { get; set; } = "Open full page";
    [ObservableProperty] public partial string TextOpenPlaylist { get; set; } = "Open playlist";
    [ObservableProperty] public partial string TextEditable { get; set; } = "• Editable";
    [ObservableProperty] public partial string TextPopularSongs { get; set; } = "Popular songs";
    [ObservableProperty] public partial string TextShowAll { get; set; } = "Show all";
    [ObservableProperty] public partial string TextSinglesAndEps { get; set; } = "Singles & EPs";
    [ObservableProperty] public partial string TextBack { get; set; } = "Back";
    [ObservableProperty] public partial string TextEditablePlaylist { get; set; } = "Editable playlist";
    [ObservableProperty] public partial string TextReadOnlyPlaylist { get; set; } = "Shared playlist • Read-only";
    [ObservableProperty] public partial string TextSearchAndAddSong { get; set; } = "Search and add song";
    [ObservableProperty] public partial string TextSearchSongInYtMusic { get; set; } = "Search songs on YouTube Music...";
    [ObservableProperty] public partial string TextSongsInPlaylist { get; set; } = "Songs in playlist";
    [ObservableProperty] public partial string TextMoveUp { get; set; } = "Move up";
    [ObservableProperty] public partial string TextMoveDown { get; set; } = "Move down";
    [ObservableProperty] public partial string TextRemoveFromPlaylist { get; set; } = "Remove from playlist";
    [ObservableProperty] public partial string TextNoSongPlaying { get; set; } = "No song playing";
    [ObservableProperty] public partial string TextPreviousSong { get; set; } = "Previous track";
    [ObservableProperty] public partial string TextNextSong { get; set; } = "Next track";
    [ObservableProperty] public partial string TextPlayPause { get; set; } = "Play / Pause";
    [ObservableProperty] public partial string TextRepeatMode { get; set; } = "Repeat mode";
    [ObservableProperty] public partial string TextMute { get; set; } = "Mute / Unmute";
    [ObservableProperty] public partial string TextFullScreen { get; set; } = "Full screen";
    [ObservableProperty] public partial string TextCloseFullScreen { get; set; } = "Close full screen";
    [ObservableProperty] public partial string TextLyrics { get; set; } = "Lyrics";
    [ObservableProperty] public partial string TextLikeSong { get; set; } = "Like";
    [ObservableProperty] public partial string TextDislikeSong { get; set; } = "Dislike";
    [ObservableProperty] public partial string TextAutoplayTooltip { get; set; } = "Infinite Radio (Autoplay) 🎶 - Automatically plays similar songs when queue ends";
    [ObservableProperty] public partial string TextReloadLyrics { get; set; } = "Reload lyrics";
    [ObservableProperty] public partial string TextNoLyricsFound { get; set; } = "No lyrics found for this song.";
    [ObservableProperty] public partial string TextTryAgainOrSelectOther { get; set; } = "Try again or select another song.";
    [ObservableProperty] public partial string TextTryAgain { get; set; } = "Try again";
    [ObservableProperty] public partial string TextLoadingLyrics { get; set; } = "Loading lyrics...";
    [ObservableProperty] public partial string TextShowHideWindow { get; set; } = "Show / Hide window";

    private async Task UpdateLocalizedStringsAsync(CultureInfo culture)
    {
        string targetLang = culture.TwoLetterISOLanguageName;
        var dict = await _translationService.GetDictionaryAsync(targetLang);

        // Aktualizovat centrální Loc instanci pro DataTemplates
        Loc.Instance.ApplyDictionary(dict);

        // Aktualizovat properties ve ViewModelu na MainThread
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var type = this.GetType();
            foreach (var kvp in dict)
            {
                var prop = type.GetProperty(kvp.Key);
                if (prop != null && prop.CanWrite && prop.PropertyType == typeof(string))
                {
                    prop.SetValue(this, kvp.Value);
                }
            }

            RefreshMoodFiltersForLanguage();
            OnPropertyChanged(nameof(FullScreenToggleTooltip));
        });
    }

    private void RefreshMoodFiltersForLanguage()
    {
        if (MoodFilters.Count >= 5)
        {
            MoodFilters[0].Title = TextFilterAll;
            MoodFilters[1].Title = TextFilterRelax;
            MoodFilters[2].Title = TextFilterEnergy;
            MoodFilters[3].Title = TextFilterWorkout;
            MoodFilters[4].Title = TextFilterFocus;
        }
    }
    // --- Konec lokalizace ---

    // Přehrávač
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullScreenToggleGlyph))]
    [NotifyPropertyChangedFor(nameof(FullScreenToggleTooltip))]
    [NotifyPropertyChangedFor(nameof(IsFullScreenQueueActive))]
    [NotifyPropertyChangedFor(nameof(IsFullScreenLyricsActive))]
    public partial bool IsFullScreenPlayerVisible { get; set; }

    public string FullScreenToggleGlyph => IsFullScreenPlayerVisible ? "\uE73F" : "\uE740";
    public string FullScreenToggleTooltip => IsFullScreenPlayerVisible ? Loc.Instance.TextCloseFullScreen : Loc.Instance.TextFullScreen;
    public bool IsFullScreenQueueActive => IsFullScreenPlayerVisible && !IsKaraokeMode;
    public bool IsFullScreenLyricsActive => IsFullScreenPlayerVisible && IsKaraokeMode;

    [RelayCommand]
    private void ToggleFullScreenPlayer()
    {
        IsFullScreenPlayerVisible = !IsFullScreenPlayerVisible;
    }

    [RelayCommand]
    private void ToggleFullScreenQueue()
    {
        if (IsFullScreenPlayerVisible && !IsKaraokeMode)
        {
            IsFullScreenPlayerVisible = false;
            return;
        }

        IsKaraokeMode = false;
        IsFullScreenPlayerVisible = true;
    }

    [RelayCommand]
    private async Task ToggleFullScreenLyricsAsync()
    {
        if (IsFullScreenPlayerVisible && IsKaraokeMode)
        {
            IsFullScreenPlayerVisible = false;
            return;
        }

        IsKaraokeMode = true;
        IsFullScreenPlayerVisible = true;
        if (LyricsLines.Count == 0 && CurrentSong != null)
        {
            await LoadLyricsForCurrentSongAsync();
        }
    }

    [RelayCommand]
    private void ExitApplication()
    {
        App.ExitApplication();
    }

    [RelayCommand]
    public async Task CheckForUpdatesAsync()
    {
        if (IsUpdateCheckInProgress || IsUpdateDownloading) return;

        IsUpdateCheckInProgress = true;
        HasUpdateError = false;
        IsUpdateAvailable = false;
        IsUpToDate = false;
        UpdateStatusMessage = TextCheckingForUpdates;

        try
        {
            var result = await _updateService.CheckForUpdatesAsync();
            _lastUpdateResult = result;

            if (!result.IsSuccess)
            {
                HasUpdateError = true;
                UpdateStatusMessage = result.ErrorMessage ?? "Chyba při kontrole aktualizací.";
            }
            else
            {
                LatestAppVersion = result.LatestVersionTag ?? result.LatestVersion?.ToString() ?? "";
                UpdateReleaseNotes = result.ReleaseNotes ?? string.Empty;
                UpdateReleaseUrl = result.ReleaseUrl ?? string.Empty;

                if (result.IsUpdateAvailable)
                {
                    IsUpdateAvailable = true;
                    UpdateStatusMessage = $"{TextUpdateAvailable} ({LatestAppVersion})";

                    UpdateNotificationTitle = $"K dispozici je nová verze {LatestAppVersion}";
                    UpdateNotificationMessage = !string.IsNullOrWhiteSpace(result.ReleaseTitle) && result.ReleaseTitle != LatestAppVersion
                        ? $"{result.ReleaseTitle} – kliknutím na tlačítko spustíte stažení a automatickou instalaci."
                        : "Byla nalezena nová verze aplikace Melodium. Chcete ji nyní stáhnout a aktualizovat?";
                    IsUpdateNotificationOpen = true;
                }
                else
                {
                    IsUpToDate = true;
                    UpdateStatusMessage = $"{TextAppUpToDate} ({CurrentAppVersion})";
                    IsUpdateNotificationOpen = false;
                }
            }
        }
        catch (Exception ex)
        {
            HasUpdateError = true;
            UpdateStatusMessage = $"Chyba: {ex.Message}";
        }
        finally
        {
            IsUpdateCheckInProgress = false;
        }
    }

    public async Task CheckForUpdatesOnStartupAsync()
    {
        // Počkáme pár sekund po startu, aby aplikace hladce načetla rozhraní a knihovnu
        await Task.Delay(4000);

        try
        {
            var result = await _updateService.CheckForUpdatesAsync();
            if (result != null && result.IsSuccess && result.IsUpdateAvailable)
            {
                _lastUpdateResult = result;
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    LatestAppVersion = result.LatestVersionTag ?? result.LatestVersion?.ToString() ?? "";
                    UpdateReleaseNotes = result.ReleaseNotes ?? string.Empty;
                    UpdateReleaseUrl = result.ReleaseUrl ?? string.Empty;
                    IsUpdateAvailable = true;
                    UpdateStatusMessage = $"{TextUpdateAvailable} ({LatestAppVersion})";

                    UpdateNotificationTitle = $"Dostupná nová verze {LatestAppVersion}";
                    UpdateNotificationMessage = !string.IsNullOrWhiteSpace(result.ReleaseTitle) && result.ReleaseTitle != LatestAppVersion
                        ? $"{result.ReleaseTitle} – kliknutím na tlačítko spustíte stažení a automatickou instalaci."
                        : "Byla vydána nová verze aplikace Melodium. Chcete ji nyní stáhnout a aktualizovat?";
                    IsUpdateNotificationOpen = true;
                });
            }
        }
        catch
        {
            // Tichá ignorace při chybě během startu (např. offline režim)
        }
    }

    [RelayCommand]
    public async Task DownloadAndInstallUpdateAsync()
    {
        if (IsUpdateDownloading) return;
        if (_lastUpdateResult == null || string.IsNullOrWhiteSpace(_lastUpdateResult.DownloadUrl))
        {
            OpenUpdateOnGitHub();
            return;
        }

        IsUpdateDownloading = true;
        UpdateDownloadProgress = 0;
        UpdateDownloadProgressText = "Příprava stahování...";
        HasUpdateError = false;
        UpdateStatusMessage = "Stahuji aktualizaci...";

        _updateDownloadCts = new System.Threading.CancellationTokenSource();

        var progress = new Progress<UpdateDownloadProgressInfo>(info =>
        {
            UpdateDownloadProgress = info.ProgressPercentage;
            string receivedMb = (info.BytesReceived / 1024.0 / 1024.0).ToString("0.0");
            string totalMb = info.TotalBytes > 0 ? (info.TotalBytes / 1024.0 / 1024.0).ToString("0.0") : "?";
            UpdateDownloadProgressText = $"{info.ProgressPercentage:0.0} % ({receivedMb} MB / {totalMb} MB)";
        });

        try
        {
            string downloadedFile = await _updateService.DownloadUpdateAsync(
                _lastUpdateResult.DownloadUrl,
                _lastUpdateResult.DownloadFileName ?? "Melodium-Setup-x64.msi",
                progress,
                _updateDownloadCts.Token,
                _lastUpdateResult.DownloadSha256);

            UpdateStatusMessage = "Aktualizace stažena. Spouštím instalaci a restartuji aplikaci...";
            UpdateDownloadProgressText = "100 % – Instaluji...";
            await Task.Delay(400);

            _updateService.LaunchInstallerAndExit(downloadedFile);
        }
        catch (OperationCanceledException)
        {
            IsUpdateDownloading = false;
            UpdateStatusMessage = "Stahování aktualizace bylo zrušeno.";
        }
        catch (Exception ex)
        {
            HasUpdateError = true;
            UpdateStatusMessage = $"Chyba při stahování aktualizace: {ex.Message}";
            IsUpdateDownloading = false;
        }
    }

    [RelayCommand]
    public void OpenUpdateOnGitHub()
    {
        try
        {
            const string fallbackUrl = "https://github.com/LolFailKO352/Melodium/releases";
            string url = SecurityValidators.IsTrustedGitHubUrl(UpdateReleaseUrl, allowAssetDomains: false)
                ? UpdateReleaseUrl
                : fallbackUrl;

            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseGlyph))]
    public partial bool IsPlaying { get; set; }

    public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCurrentSongNotNull))]
    [NotifyPropertyChangedFor(nameof(IsCurrentSongNull))]
    public partial SongModel? CurrentSong { get; set; }

    partial void OnCurrentSongChanged(SongModel? oldValue, SongModel? newValue)
    {
        if (newValue != null)
        {
            _audioService.UpdateMediaMetadata(newValue.Title, newValue.Artist, newValue.ThumbnailUrl, canPrevious: true, canNext: true);
        }
        else
        {
            _audioService.ClearMediaMetadata();
        }

        if (_isRestoringSession)
        {
            _audioService.UpdateMediaPlaybackStatus(false);
            UpdateQueuePlayingStates();
            return;
        }

        // Pokud šlo jen o doplnění metadat (názvu/interpreta) u té samé právě hrané skladby, neresetovat čas ani pozici
        bool sameTrackMetadataRefresh = oldValue != null && newValue != null &&
            string.Equals(oldValue.VideoId, newValue.VideoId, StringComparison.Ordinal);
        if (sameTrackMetadataRefresh)
        {
            double curDur = DurationSeconds > 0 ? DurationSeconds : DiscordRpcService.ParseDurationToSeconds(newValue?.Duration);
            _discordRpcService?.UpdatePlaybackState(newValue, IsPlaying, PositionSeconds, curDur);
            UpdateQueuePlayingStates();
            return;
        }

        _lastReportedDurationSeconds = 0;
        PositionSeconds = 0;
        DurationSeconds = 0;
        double dur = DiscordRpcService.ParseDurationToSeconds(newValue?.Duration);
        _discordRpcService?.UpdatePlaybackState(newValue, IsPlaying, 0, dur);
        _loungeReceiver?.UpdateLocalState(newValue, IsPlaying, 0, dur, (int)(Volume * 100), pushImmediately: true, currentIndex: CurrentQueueIndex);
        UpdateQueuePlayingStates();
    }

    public bool IsCurrentSongNotNull => CurrentSong != null;
    public bool IsCurrentSongNull => CurrentSong == null;

    [ObservableProperty]
    public partial SongModel? SelectedSong { get; set; }

    partial void OnSelectedSongChanged(SongModel? value)
    {
        if (value != null)
        {
            _ = PlaySongAsync(value);
            SelectedSong = null;
        }
    }

    [ObservableProperty]
    public partial string PlayPauseIcon { get; set; } = "▶";

    partial void OnIsPlayingChanged(bool value)
    {
        PlayPauseIcon = value ? "⏸" : "▶";
        _discordRpcService?.UpdatePlaybackState(CurrentSong, value, PositionSeconds, DurationSeconds);
        _loungeReceiver?.UpdateLocalState(CurrentSong, value, PositionSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true);
        UpdateQueuePlayingStates();
    }

    public void UpdateQueuePlayingStates()
    {
        if (PlaybackQueue == null) return;
        string? curId = CurrentSong?.VideoId;
        bool playing = IsPlaying;
        foreach (var song in PlaybackQueue)
        {
            bool isCurrent = curId != null && song.VideoId == curId;
            bool isCurrPlaying = isCurrent && playing;
            if (song.IsCurrent != isCurrent) song.IsCurrent = isCurrent;
            if (song.IsCurrentlyPlaying != isCurrPlaying) song.IsCurrentlyPlaying = isCurrPlaying;
        }
    }

    [ObservableProperty]
    public partial string LibraryTab { get; set; } = "Liked"; // Liked, Songs, Playlists, Albums, Artists

    [RelayCommand]
    private void SetLibraryTab(string tabName)
    {
        LibraryTab = tabName;
    }

    [ObservableProperty]
    public partial double Volume { get; set; } = 0.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeGlyph))]
    public partial string VolumeIcon { get; set; } = "\uE767";

    public string VolumeGlyph => VolumeIcon;

    [ObservableProperty]
    public partial string VolumePercentageText { get; set; } = "50 %";

    partial void OnVolumeChanged(double value)
    {
        _audioService.Volume = (float)value;
        _telemetryService?.SetVolume(value);
        VolumePercentageText = $"{(int)Math.Round(value * 100)} %";

        if (IsCasting && _castService != null && (DateTime.UtcNow - _lastCastVolumeSendUtc).TotalMilliseconds >= 120)
        {
            _lastCastVolumeSendUtc = DateTime.UtcNow;
            _ = _castService.SetVolumeAsync(value);
        }
        _loungeReceiver?.UpdateLocalState(CurrentSong, IsPlaying, PositionSeconds, DurationSeconds, (int)(value * 100));
        
        if (value <= 0)
            VolumeIcon = "\uE74F"; // Mute
        else if (value < 0.33)
            VolumeIcon = "\uE992"; // Volume 1
        else if (value < 0.66)
            VolumeIcon = "\uE993"; // Volume 2
        else
            VolumeIcon = "\uE767"; // Volume 3
    }

    [ObservableProperty]
    public partial string PositionText { get; set; } = "0:00";

    [ObservableProperty]
    public partial string DurationText { get; set; } = "0:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressRatio))]
    public partial double PositionSeconds { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressRatio))]
    public partial double DurationSeconds { get; set; }

    public double ProgressRatio => DurationSeconds > 0 ? PositionSeconds / DurationSeconds : 0;

    // Kolekce
    public ObservableCollection<SongModel> SearchResults { get; } = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchResultsEmpty))]
    public partial bool HasSearched { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchResultsEmpty))]
    public partial bool HasSongResults { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchResultsEmpty))]
    public partial bool HasAlbumResults { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchResultsEmpty))]
    public partial bool HasArtistResults { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchResultsEmpty))]
    public partial bool HasPlaylistResults { get; set; }

    public bool IsSearchResultsEmpty => HasSearched && !IsBusy &&
        !HasSongResults &&
        !HasAlbumResults &&
        !HasArtistResults &&
        !HasPlaylistResults;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArtistAlbums))]
    [NotifyPropertyChangedFor(nameof(HasArtistSingles))]
    [NotifyPropertyChangedFor(nameof(HasArtistRelatedArtists))]
    [NotifyPropertyChangedFor(nameof(HasArtistFeaturedPlaylists))]
    public partial ArtistDetailsModel? CurrentArtist { get; set; }

    public bool HasArtistAlbums => CurrentArtist?.Albums.Count > 0;
    public bool HasArtistSingles => CurrentArtist?.Singles.Count > 0;
    public bool HasArtistRelatedArtists => CurrentArtist?.RelatedArtists.Count > 0;
    public bool HasArtistFeaturedPlaylists => CurrentArtist?.FeaturedPlaylists.Count > 0;

    [ObservableProperty]
    public partial bool IsArtistLoading { get; set; }

    [ObservableProperty]
    public partial PlaylistModel? CurrentPlaylist { get; set; }

    [ObservableProperty]
    public partial bool IsPlaylistLoading { get; set; }

    public ObservableCollection<SongModel> CurrentPlaylistSongs { get; } = new();

    [ObservableProperty]
    public partial string PlaylistSearchQuery { get; set; } = string.Empty;

    public ObservableCollection<SongModel> PlaylistSearchResults { get; } = new();

    [ObservableProperty]
    public partial bool IsSearchingSongsToAdd { get; set; }

    private sealed record NavigationHistoryEntry(
        string ViewName,
        string? ArtistId = null,
        string? ArtistName = null,
        ArtistDetailsModel? ArtistSnapshot = null,
        PlaylistModel? Playlist = null,
        List<SongModel>? PlaylistSongsSnapshot = null,
        string? SearchQuery = null);

    private const int MaxNavigationHistoryDepth = 50;
    private readonly List<NavigationHistoryEntry> _backStack = new();
    private readonly List<NavigationHistoryEntry> _forwardStack = new();
    private string? _lastNavigatedSearchQuery;

    [ObservableProperty]
    public partial bool CanGoBack { get; set; }

    [ObservableProperty]
    public partial bool CanGoForward { get; set; }
    public ObservableCollection<HomeSectionModel> HomeSections { get; } = new();

    [ObservableProperty]
    public partial bool HasHomeSections { get; set; }

    public ObservableCollection<SongModel> HomeRecommendations { get; } = new();

    // --- Microsoft Store Style Hero Spotlight & Trending ---
    public ObservableCollection<SongModel> HeroSpotlightItems { get; } = new();

    [ObservableProperty]
    public partial int HeroSpotlightIndex { get; set; } = 0;

    [ObservableProperty]
    public partial SongModel? FeaturedSpotlightSong { get; set; }

    [ObservableProperty]
    public partial string FeaturedSpotlightTitle { get; set; } = "Melodium Mix";

    [ObservableProperty]
    public partial string FeaturedSpotlightSubtitle { get; set; } = "Poslouchejte své oblíbené skladby a playlisty bez omezení";

    [ObservableProperty]
    public partial string? FeaturedSpotlightThumbnail { get; set; }

    public ObservableCollection<SongModel> TrendingSongs { get; } = new();
    private int _trendingSongsOffset = 0;

    public ObservableCollection<HomeItemModel> TrendingAlbumsAndPlaylists { get; } = new();
    private int _trendingAlbumsOffset = 0;

    public ObservableCollection<SongModel> LikedSongs { get; } = new();

    [ObservableProperty]
    public partial bool IsLikedSongsLoading { get; set; }

    [ObservableProperty]
    public partial int LikedSongsCount { get; set; }

    public ObservableCollection<SongModel> LibrarySongs { get; } = new();
    public ObservableCollection<PlaylistModel> LibraryPlaylists { get; } = new();
    public ObservableCollection<PlaylistModel> EditablePlaylists { get; } = new();
    public ObservableCollection<AlbumModel> LibraryAlbums { get; } = new();
    public ObservableCollection<ArtistModel> LibraryArtists { get; } = new();
    public ObservableCollection<SongModel> PlaybackQueue { get; } = new();
    public ObservableCollection<SongModel> LibraryBasedRecommendations { get; } = new();

    [ObservableProperty]
    public partial bool HasPersonalizedRecommendations { get; set; }

    [ObservableProperty]
    public partial int CurrentQueueIndex { get; set; } = -1;

    [ObservableProperty]
    public partial bool IsShuffle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatGlyph))]
    [NotifyPropertyChangedFor(nameof(IsRepeatActive))]
    public partial int RepeatMode { get; set; } // 0 = Off, 1 = Repeat Queue, 2 = Repeat Song

    public bool IsRepeatActive => RepeatMode > 0;

    public string RepeatGlyph => RepeatMode switch
    {
        1 => "\uE8EE",
        2 => "\uE8ED",
        _ => "\uE8EE"
    };

    public string QueueCountText => $"{TextSongsInQueueLabel} {PlaybackQueue.Count}";

    // --- Přehrávač: Autoplay & Like/Dislike 🎶 ---
    [ObservableProperty] public partial bool IsAutoplayEnabled { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentSongLikeGlyph))]
    public partial bool IsCurrentSongLiked { get; set; }

    public string CurrentSongLikeGlyph => IsCurrentSongLiked ? "\uEB52" : "\uEB51";

    // --- Explore & Náladové kategorie 🎶 ---
    [ObservableProperty] public partial ObservableCollection<SongModel> ExploreCharts { get; set; } = new();
    [ObservableProperty] public partial ObservableCollection<MoodModel> MoodCategories { get; set; } = new();
    [ObservableProperty] public partial ObservableCollection<MoodFilterModel> MoodFilters { get; set; } = new();
    [ObservableProperty] public partial string SelectedMood { get; set; } = "Vše";
    [ObservableProperty] public partial bool IsExploreLoading { get; set; }

    // --- Rozšířené vyhledávací filtry ---
    [ObservableProperty] public partial string SelectedSearchFilter { get; set; } = "Vše";
    [ObservableProperty] public partial ObservableCollection<AlbumModel> SearchResultsAlbums { get; set; } = new();
    [ObservableProperty] public partial ObservableCollection<ArtistModel> SearchResultsArtists { get; set; } = new();
    [ObservableProperty] public partial ObservableCollection<PlaylistModel> SearchResultsPlaylists { get; set; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullScreenQueueActive))]
    [NotifyPropertyChangedFor(nameof(IsFullScreenLyricsActive))]
    public partial bool IsKaraokeMode { get; set; }

    [ObservableProperty]
    public partial bool IsLyricsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasLyrics { get; set; }

    [ObservableProperty]
    public partial bool IsSyncedLyrics { get; set; }

    [ObservableProperty]
    public partial string? LyricsSource { get; set; }

    [ObservableProperty]
    public partial LyricLineModel? CurrentLyricLine { get; set; }

    public ObservableCollection<LyricLineModel> LyricsLines { get; } = new();

    public event Action<LyricLineModel>? ActiveLyricChanged;

    // --- Stav obnovené relace & Resume z jiného zařízení ---
    private bool _isRestoredSessionPending;
    private bool _isRestoringSession;
    private double _restoredPositionSeconds;

    [ObservableProperty]
    public partial bool HasCrossDeviceResumeSong { get; set; }

    [ObservableProperty]
    public partial SongModel? CrossDeviceResumeSong { get; set; }

    [ObservableProperty]
    public partial string CrossDeviceResumeDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial SongModel? SelectedQueueSong { get; set; }

    partial void OnSelectedQueueSongChanged(SongModel? value)
    {
        if (value != null && value != CurrentSong)
        {
            _ = PlayFromQueueAsync(value);
        }
    }

    [RelayCommand]
    private async Task NotImplemented(string? featureName)
    {
        StatusMessage = $"{await _translationService.TranslateAsync("Zatím nepodporováno:", SelectedLanguage?.TwoLetterISOLanguageName ?? "cs")} {featureName ?? "tato funkce"}";
    }

    [RelayCommand]
    public async Task ShuffleAndPlayLibraryAsync()
    {
        if (LibrarySongs.Count == 0)
        {
            StatusMessage = TextStatusLibraryEmpty;
            PlaybackQueue.Clear();
            _originalQueue.Clear();
            
            // Fallback: Use HomeRecommendations if LibrarySongs is empty
            var fallbackSongs = HomeRecommendations.Count > 0 ? HomeRecommendations.ToList() : SearchResults.ToList();
            
            if (fallbackSongs.Count == 0)
            {
                StatusMessage = TextStatusShuffleFailed;
                return;
            }

            foreach (var song in fallbackSongs)
            {
                PlaybackQueue.Add(song);
                _originalQueue.Add(song);
            }
        }
        else
        {
            PlaybackQueue.Clear();
            _originalQueue.Clear();
            
            foreach (var song in LibrarySongs)
            {
                PlaybackQueue.Add(song);
                _originalQueue.Add(song);
            }
        }

        CurrentQueueIndex = 0;
        IsShuffle = true;
        ApplyShuffle();
        
        await PlayQueueCurrentSongAsync();
        IsBusy = false;
    }

    [RelayCommand]
    public async Task PlayLikedSongsAsync()
    {
        if (LikedSongs.Count == 0) return;

        PlaybackQueue.Clear();
        _originalQueue.Clear();

        foreach (var song in LikedSongs)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }

        CurrentQueueIndex = 0;
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task ShuffleLikedSongsAsync()
    {
        if (LikedSongs.Count == 0) return;

        PlaybackQueue.Clear();
        _originalQueue.Clear();

        foreach (var song in LikedSongs)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }

        CurrentQueueIndex = 0;
        IsShuffle = true;
        ApplyShuffle();
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task OpenLikedSongsPlaylistAsync()
    {
        var likedPlaylist = new PlaylistModel
        {
            Id = "VLLM",
            Title = "Oblíbené skladby",
            Creator = "Automatický playlist",
            Description = "Skladby, které jste označili jako oblíbené v YouTube Music",
            ThumbnailUrl = "https://www.gstatic.com/youtube/media/ytm/images/pbg/liked-songs-delhi-1200.png",
            SongCount = LikedSongsCount > 0 ? LikedSongsCount : LikedSongs.Count,
            CanEdit = true
        };
        await OpenPlaylistAsync(likedPlaylist);
    }

    [RelayCommand]
    public async Task PlayLikedSongItemAsync(SongModel? song)
    {
        if (song == null) return;

        PlaybackQueue.Clear();
        _originalQueue.Clear();

        foreach (var s in LikedSongs)
        {
            PlaybackQueue.Add(s);
            _originalQueue.Add(s);
        }

        int index = LikedSongs.IndexOf(song);
        CurrentQueueIndex = index >= 0 ? index : 0;
        await PlayQueueCurrentSongAsync();
    }

    private readonly DiscordRpcService _discordRpcService;
    private readonly LyricsService _lyricsService;

    public MainViewModel(MelodiumService ytService, IAudioService audioService, TranslationService translationService, DiscordRpcService discordRpcService, LyricsService lyricsService, UpdateService updateService, WebViewAuthService webViewAuthService, PlaybackTelemetryService telemetryService, RecapStatsService recapStatsService, GoogleCastService castService, YouTubeLoungeReceiverService loungeReceiver)
    {
        _ytService = ytService;
        _audioService = audioService;
        _translationService = translationService;
        _discordRpcService = discordRpcService;
        _lyricsService = lyricsService;
        _updateService = updateService;
        _webViewAuthService = webViewAuthService;
        _telemetryService = telemetryService;
        _recapStatsService = recapStatsService;
        _castService = castService;
        _loungeReceiver = loungeReceiver;

        var savedClientVer = Preferences.Default.Get<string?>("ytm_client_version", null);
        if (!string.IsNullOrWhiteSpace(savedClientVer))
        {
            _ytService.SetClientVersion(savedClientVer);
        }

        _ytService.OnAuthRefreshRequested = () => TrySilentRefreshSessionAsync(force: false);
        _ytService.CookiesUpdated += PersistUpdatedCookies;

        IsGoogleTelemetryEnabled = Preferences.Default.Get("IsGoogleTelemetryEnabled", true);
        _telemetryService.IsEnabled = IsGoogleTelemetryEnabled;
        _telemetryService.SetVolume(Volume);
        _telemetryService.TelemetryPingSent += _ => MainThread.BeginInvokeOnMainThread(UpdateGoogleTelemetryStatusText);
        _recapStatsService.StatsUpdated += () => MainThread.BeginInvokeOnMainThread(RefreshLocalRecap);
        UpdateGoogleTelemetryStatusText();
        RefreshLocalRecap();

        // Google Cast události
        _castService.PlaybackStateUpdated += OnCastPlaybackStateUpdated;
        _castService.RemoteMediaFinished += () => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (IsCasting) OnAudioMediaEnded();
        });
        _castService.Disconnected += name => MainThread.BeginInvokeOnMainThread(() =>
        {
            IsCasting = false;
            ConnectedCastDeviceName = null;
            CastStatusMessage = $"Odpojeno od {name}.";
            StatusMessage = $"Google Cast odpojeno ({name}).";
        });

        // Načíst dříve spárovaná Xbox / TV zařízení (TV kód) do seznamu
        foreach (var saved in _castService.GetSavedLoungeDevices())
        {
            CastDevices.Add(saved);
        }
        HasCastDevices = CastDevices.Count > 0;

        // YouTube Lounge Receiver (ovládání Melodia z telefonu)
        _loungeReceiver.StatusChanged += SyncLoungeStateToUi;
        _loungeReceiver.CommandReceived += cmd => _ = HandleLoungeRemoteCommandAsync(cmd);
        _loungeReceiver.ConfirmDialPairingAsync = ConfirmDialPairingOnUiAsync;
        IsLoungeReceiverEnabled = Preferences.Default.Get("IsLoungeReceiverEnabled", false);

        // Periodická kontrola oboustranného Continuity (pouze když Melodium zrovna nehraje, každých 90 s)
        _continuityPollTimer = new System.Threading.Timer(_ =>
        {
            if (IsLoggedIn && !IsPlaying)
            {
                _ = CheckCrossDeviceResumeAsync(ignoreDismissed: false);
            }
        }, null, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(90));

        CurrentAppVersion = UpdateService.GetCurrentVersionDisplay();

        InitializeMoodFilters();
        LoadRecentSearchQueries();

        // 1. Obnovení minulé relace přehrávání (poslední poslouchaná skladba a fronta)
        RestorePlaybackSession();

        // 2. Inicializace Discord RPC se znalostí již obnovené relace
        IsDiscordRpcEnabled = Preferences.Default.Get("IsDiscordRpcEnabled", false);
        IsCloseToTrayEnabled = Preferences.Default.Get("IsCloseToTrayEnabled", false);
        MouseSideButtonMode = Math.Clamp(Preferences.Default.Get("MouseSideButtonMode", 0), 0, 2);
        _discordRpcService.HandleSettingsChanged();

        _audioService.Volume = (float)Volume;

        // Hook up audio service events
        _audioService.PositionChanged += OnAudioPositionChanged;
        _audioService.MediaEnded += OnAudioMediaEnded;
        _audioService.PlaybackStateChanged += OnAudioPlaybackStateChanged;
        _audioService.PlaybackError += OnAudioPlaybackError;

        // Windows SMTC (notifikační centrum, zamykací obrazovka, klávesnice, Bluetooth sluchátka)
        _audioService.MediaPlayRequested += () =>
        {
            if (!IsPlaying && CurrentSong != null)
            {
                _ = PlayPauseAsync();
            }
        };
        _audioService.MediaPauseRequested += () =>
        {
            if (IsPlaying)
            {
                _ = PlayPauseAsync();
            }
        };
        _audioService.MediaStopRequested += () =>
        {
            _audioService.Stop();
            IsPlaying = false;
            _audioService.UpdateMediaPlaybackStatus(false, isStopped: true);
        };
        _audioService.MediaNextRequested += () => _ = PlayNextSongAsync();
        _audioService.MediaPreviousRequested += () => _ = PlayPreviousSongAsync();
        _audioService.MediaSeekRequested += pos => SeekTo(pos);
        _audioService.MediaShuffleRequested += requested =>
        {
            if (IsShuffle != requested)
            {
                ToggleShuffle();
            }
        };
        _audioService.MediaRepeatRequested += requestedMode =>
        {
            RepeatMode = Math.Clamp(requestedMode, 0, 2);
            _audioService.UpdateMediaModes(IsShuffle, RepeatMode);
        };
        _audioService.UpdateMediaModes(IsShuffle, RepeatMode);

        // Načtení jazyků
        var cultures = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
            .OrderBy(c => c.NativeName)
            .ToList();
        foreach (var c in cultures)
        {
            if (!string.IsNullOrEmpty(c.NativeName))
            {
                Languages.Add(c);
            }
        }

        var savedLang = Preferences.Default.Get("AppLanguage", "en");
        SelectedLanguage = Languages.FirstOrDefault(c => c.TwoLetterISOLanguageName.Equals(savedLang, StringComparison.OrdinalIgnoreCase))
                        ?? Languages.FirstOrDefault(c => c.Name.Equals(savedLang, StringComparison.OrdinalIgnoreCase))
                        ?? Languages.FirstOrDefault(c => c.TwoLetterISOLanguageName == "en")
                        ?? Languages.FirstOrDefault();

        // Načteme uložené přihlášení a knihovnu při startu
        _ = Task.Run(LoadSavedSessionAsync);

        // Zkontrolujeme dostupnost aktualizací na pozadí při startu
        _ = Task.Run(CheckForUpdatesOnStartupAsync);
    }

    private void InitializeMoodFilters()
    {
        MoodFilters.Clear();
        MoodFilters.Add(new() { Title = TextFilterAll, Icon = "🎶", IsSelected = true });
        MoodFilters.Add(new() { Title = TextFilterRelax, Icon = "🧘", IsSelected = false });
        MoodFilters.Add(new() { Title = TextFilterEnergy, Icon = "⚡", IsSelected = false });
        MoodFilters.Add(new() { Title = TextFilterWorkout, Icon = "🏋️", IsSelected = false });
        MoodFilters.Add(new() { Title = TextFilterFocus, Icon = "🧠", IsSelected = false });
        MoodFilters.Add(new() { Title = "Party", Icon = "🎉", IsSelected = false });
        MoodFilters.Add(new() { Title = "Rock", Icon = "🎸", IsSelected = false });
        MoodFilters.Add(new() { Title = "Pop", Icon = "🎤", IsSelected = false });
        MoodFilters.Add(new() { Title = "Hip-Hop", Icon = "🎧", IsSelected = false });
    }

    private double _lastReportedDurationSeconds = 0;

    private void OnAudioPositionChanged(TimeSpan position, TimeSpan duration)
    {
        _telemetryService.OnPositionTick(position.TotalSeconds, duration.TotalSeconds, IsPlaying);
        _recapStatsService.OnPlaybackTick(IsPlaying);

        void ApplyUiUpdate()
        {
            PositionSeconds = position.TotalSeconds;
            DurationSeconds = duration.TotalSeconds;

            int posSec = (int)position.TotalSeconds;
            if (posSec != _lastPositionTextSec)
            {
                _lastPositionTextSec = posSec;
                PositionText = position.ToString(@"m\:ss");
            }

            int durSec = duration.TotalSeconds > 0 ? (int)duration.TotalSeconds : 0;
            if (durSec != _lastDurationTextSec)
            {
                _lastDurationTextSec = durSec;
                DurationText = durSec > 0 ? duration.ToString(@"m\:ss") : "0:00";
            }

            if (IsKaraokeMode && IsSyncedLyrics && LyricsLines.Count > 0)
            {
                UpdateActiveLyricLine(position);
            }

            // Synchronizovat s Discord RPC i YouTube Lounge telefonem, jakmile přehrávač zjistí přesnou délku skladby
            if (duration.TotalSeconds > 0 && Math.Abs(_lastReportedDurationSeconds - duration.TotalSeconds) > 1.0)
            {
                _lastReportedDurationSeconds = duration.TotalSeconds;
                _discordRpcService?.UpdatePlaybackState(CurrentSong, IsPlaying, position.TotalSeconds, duration.TotalSeconds);
                _loungeReceiver?.UpdateLocalState(CurrentSong, IsPlaying, position.TotalSeconds, duration.TotalSeconds, (int)(Volume * 100), pushImmediately: true, currentIndex: CurrentQueueIndex);
            }
        }

        if (MainThread.IsMainThread)
        {
            ApplyUiUpdate();
        }
        else
        {
            MainThread.BeginInvokeOnMainThread(ApplyUiUpdate);
        }
    }

    private void UpdateActiveLyricLine(TimeSpan position)
    {
        if (LyricsLines.Count == 0) return;

        LyricLineModel? activeLine = null;
        var offsetPosition = position + TimeSpan.FromMilliseconds(150);

        for (int i = 0; i < LyricsLines.Count; i++)
        {
            var line = LyricsLines[i];
            var nextTime = (i + 1 < LyricsLines.Count) ? LyricsLines[i + 1].Timestamp : TimeSpan.MaxValue;
            if (offsetPosition >= line.Timestamp && offsetPosition < nextTime)
            {
                activeLine = line;
                break;
            }
        }

        if (activeLine != null && activeLine != CurrentLyricLine)
        {
            foreach (var line in LyricsLines)
            {
                line.IsActive = (line == activeLine);
            }
            CurrentLyricLine = activeLine;
            ActiveLyricChanged?.Invoke(activeLine);
        }
    }

    [RelayCommand]
    public async Task ToggleKaraokeModeAsync()
    {
        IsKaraokeMode = !IsKaraokeMode;
        if (IsKaraokeMode && LyricsLines.Count == 0 && CurrentSong != null)
        {
            await LoadLyricsForCurrentSongAsync();
        }
    }

    [RelayCommand]
    public void SeekToLyric(LyricLineModel? line)
    {
        if (line != null && line.Timestamp > TimeSpan.Zero)
        {
            SeekTo(line.Timestamp);
        }
    }

    [RelayCommand]
    public async Task LoadLyricsForCurrentSongAsync()
    {
        if (CurrentSong == null)
        {
            LyricsLines.Clear();
            HasLyrics = false;
            return;
        }

        IsLyricsLoading = true;
        HasLyrics = false;
        LyricsLines.Clear();
        CurrentLyricLine = null;

        try
        {
            var result = await _lyricsService.GetLyricsAsync(
                CurrentSong.Title,
                CurrentSong.Artist,
                DurationSeconds,
                CurrentSong.VideoId);

            if (result != null && result.Lines.Count > 0)
            {
                IsSyncedLyrics = result.IsSynced;
                LyricsSource = result.Source;
                foreach (var l in result.Lines)
                {
                    LyricsLines.Add(l);
                }
                HasLyrics = true;

                if (IsSyncedLyrics)
                {
                    UpdateActiveLyricLine(TimeSpan.FromSeconds(PositionSeconds));
                }
            }
            else
            {
                HasLyrics = false;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Chyba při stahování textu: {ex.Message}");
            HasLyrics = false;
        }
        finally
        {
            IsLyricsLoading = false;
        }
    }

    private void OnAudioMediaEnded()
    {
        _telemetryService.OnTrackEnded(CurrentSong, DurationSeconds > 0 ? DurationSeconds : PositionSeconds, willRepeatSameTrack: false);
        _recapStatsService.CommitCurrentSession();

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (RepeatMode == 2) // Repeat Song
            {
                _ = PlayQueueCurrentSongAsync();
            }
            else
            {
                _ = PlayNextSongAsync();
            }
        });
    }

    private void OnAudioPlaybackStateChanged(bool playing)
    {
        _recapStatsService.OnPlaybackStateChanged(playing);
        if (playing)
        {
            _telemetryService.OnResumed(PositionSeconds);
        }
        else
        {
            _telemetryService.OnPaused(PositionSeconds);
        }

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsPlaying = playing;
            _discordRpcService?.UpdatePlaybackState(CurrentSong, playing, PositionSeconds, DurationSeconds);
        });
    }

    private void OnAudioPlaybackError(string errorMessage)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            StatusMessage = $"{await _translationService.TranslateAsync("CHYBA:", SelectedLanguage?.TwoLetterISOLanguageName ?? "cs")} {errorMessage}";
        });
    }

    private NavigationHistoryEntry CaptureCurrentNavigationEntry()
    {
        return CurrentView switch
        {
            "Artist" => new NavigationHistoryEntry(
                "Artist",
                ArtistId: CurrentArtist?.Id,
                ArtistName: CurrentArtist?.Name,
                ArtistSnapshot: !IsArtistLoading ? CurrentArtist : null),
            "Playlist" => new NavigationHistoryEntry(
                "Playlist",
                Playlist: CurrentPlaylist,
                PlaylistSongsSnapshot: !IsPlaylistLoading && CurrentPlaylistSongs.Count > 0
                    ? CurrentPlaylistSongs.ToList()
                    : null),
            "Search" => new NavigationHistoryEntry(
                "Search",
                SearchQuery: string.IsNullOrWhiteSpace(SearchQuery) ? _lastNavigatedSearchQuery : SearchQuery.Trim()),
            _ => new NavigationHistoryEntry(CurrentView)
        };
    }

    private void PushCurrentToBackStack()
    {
        var entry = CaptureCurrentNavigationEntry();
        _backStack.Add(entry);
        if (_backStack.Count > MaxNavigationHistoryDepth)
        {
            _backStack.RemoveAt(0);
        }
        _forwardStack.Clear();
        UpdateNavigationHistoryState();
    }

    private void ClearNavigationHistory()
    {
        _backStack.Clear();
        _forwardStack.Clear();
        UpdateNavigationHistoryState();
    }

    private void UpdateNavigationHistoryState()
    {
        CanGoBack = _backStack.Count > 0;
        CanGoForward = _forwardStack.Count > 0;
    }

    private void RestoreNavigationEntry(NavigationHistoryEntry entry)
    {
        if (entry.ViewName == "Artist")
        {
            if (entry.ArtistSnapshot != null)
            {
                CurrentArtist = entry.ArtistSnapshot;
                CurrentView = "Artist";
                IsArtistLoading = false;
                OnPropertyChanged(nameof(HasArtistAlbums));
                OnPropertyChanged(nameof(HasArtistSingles));
                OnPropertyChanged(nameof(HasArtistRelatedArtists));
                OnPropertyChanged(nameof(HasArtistFeaturedPlaylists));
            }
            else if (!string.IsNullOrWhiteSpace(entry.ArtistId) || !string.IsNullOrWhiteSpace(entry.ArtistName))
            {
                _ = OpenArtistInternalAsync(entry.ArtistId, entry.ArtistName, recordHistory: false);
            }
            else
            {
                CurrentView = "Home";
            }
            return;
        }

        if (entry.ViewName == "Playlist")
        {
            if (entry.Playlist != null && entry.PlaylistSongsSnapshot != null)
            {
                CurrentPlaylist = entry.Playlist;
                CurrentPlaylistSongs.Clear();
                foreach (var song in entry.PlaylistSongsSnapshot)
                {
                    CurrentPlaylistSongs.Add(song);
                }
                CurrentView = "Playlist";
                IsPlaylistLoading = false;
                UpdateEditablePlaylists();
            }
            else if (entry.Playlist != null)
            {
                _ = OpenPlaylistInternalAsync(entry.Playlist, recordHistory: false);
            }
            else
            {
                CurrentView = "Library";
            }
            return;
        }

        if (entry.ViewName == "Search")
        {
            string? targetQuery = entry.SearchQuery;
            if (!string.IsNullOrWhiteSpace(targetQuery))
            {
                bool needsReload = !string.Equals(SearchQuery?.Trim(), targetQuery, StringComparison.OrdinalIgnoreCase)
                    || (!HasSongResults && !HasAlbumResults && !HasArtistResults && !HasPlaylistResults);
                SearchQuery = targetQuery;
                _lastNavigatedSearchQuery = targetQuery;
                CurrentView = "Search";
                if (needsReload)
                {
                    _ = PerformSearchInternalAsync(recordHistory: false);
                }
            }
            else
            {
                CurrentView = "Search";
            }
            return;
        }

        CurrentView = entry.ViewName;
        if (entry.ViewName == "Explore")
        {
            _ = LoadExploreDataAsync();
        }
        else if (entry.ViewName == "Library")
        {
            _ = LoadLibraryAsync();
        }
        else if (entry.ViewName == "Profile")
        {
            _ = LoadUserProfileAsync();
        }
    }

    [RelayCommand]
    private void Navigate(string viewName)
    {
        if (CurrentView != viewName)
        {
            PushCurrentToBackStack();
        }
        CurrentView = viewName;

        if (viewName == "Explore")
        {
            _ = LoadExploreDataAsync();
        }
        else if (viewName == "Library")
        {
            _ = LoadLibraryAsync();
        }
        else if (viewName == "Profile")
        {
            _ = LoadUserProfileAsync();
        }
    }

    [RelayCommand]
    public void GoBack()
    {
        if (_backStack.Count == 0)
        {
            if (CurrentView != "Home")
            {
                CurrentView = "Home";
            }
            UpdateNavigationHistoryState();
            return;
        }

        var current = CaptureCurrentNavigationEntry();
        var target = _backStack[^1];
        _backStack.RemoveAt(_backStack.Count - 1);

        _forwardStack.Add(current);
        if (_forwardStack.Count > MaxNavigationHistoryDepth)
        {
            _forwardStack.RemoveAt(0);
        }

        RestoreNavigationEntry(target);
        UpdateNavigationHistoryState();
    }

    [RelayCommand]
    public void GoForward()
    {
        if (_forwardStack.Count == 0)
        {
            UpdateNavigationHistoryState();
            return;
        }

        var current = CaptureCurrentNavigationEntry();
        var target = _forwardStack[^1];
        _forwardStack.RemoveAt(_forwardStack.Count - 1);

        _backStack.Add(current);
        if (_backStack.Count > MaxNavigationHistoryDepth)
        {
            _backStack.RemoveAt(0);
        }

        RestoreNavigationEntry(target);
        UpdateNavigationHistoryState();
    }

    public bool HandleMouseSideButton(bool isForward)
    {
        switch (MouseSideButtonMode)
        {
            case 0: // Navigace (Zpět / Vpřed)
                if (!isForward)
                {
                    if (IsFullScreenPlayerVisible)
                    {
                        IsFullScreenPlayerVisible = false;
                        return true;
                    }
                    if (CanGoBack)
                    {
                        GoBack();
                    }
                }
                else
                {
                    if (!IsFullScreenPlayerVisible && CanGoForward)
                    {
                        GoForward();
                    }
                }
                return true;

            case 1: // Ovládání přehrávání (Předchozí / Další skladba)
                if (isForward)
                {
                    _ = PlayNextSongAsync();
                }
                else
                {
                    _ = PlayPreviousSongAsync();
                }
                return true;

            default: // 2 = Vypnuto
                return false;
        }
    }

    [RelayCommand]
    public async Task OpenProfileAsync()
    {
        if (!IsLoggedIn)
        {
            Navigate("Login");
            return;
        }
        Navigate("Profile");
        await Task.CompletedTask;
    }

    [RelayCommand]
    public async Task OpenArtistAsync(object? param)
    {
        string? artistId = null;
        string? artistName = null;

        if (param is ArtistModel artistModel)
        {
            artistId = artistModel.Id;
            artistName = artistModel.Name;
        }
        else if (param is SongModel songModel)
        {
            artistId = songModel.ArtistId;
            artistName = songModel.Artist;
        }
        else if (param is AlbumModel albumModel)
        {
            artistName = albumModel.ArtistName;
        }
        else if (param is string str)
        {
            if (str.StartsWith("UC", StringComparison.Ordinal))
            {
                artistId = str;
            }
            else
            {
                artistName = str;
            }
        }

        if (string.IsNullOrWhiteSpace(artistId) && string.IsNullOrWhiteSpace(artistName))
        {
            return;
        }

        await OpenArtistInternalAsync(artistId, artistName, recordHistory: true);
    }

    private async Task OpenArtistInternalAsync(string? artistId, string? artistName, bool recordHistory)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            bool isSameArtist = CurrentView == "Artist"
                && CurrentArtist != null
                && ((!string.IsNullOrWhiteSpace(artistId) && string.Equals(CurrentArtist.Id, artistId, StringComparison.Ordinal))
                    || (string.IsNullOrWhiteSpace(artistId) && !string.IsNullOrWhiteSpace(artistName) && string.Equals(CurrentArtist.Name, artistName, StringComparison.OrdinalIgnoreCase)));

            if (recordHistory && !isSameArtist)
            {
                PushCurrentToBackStack();
            }

            CurrentArtist = new ArtistDetailsModel
            {
                Id = artistId ?? string.Empty,
                Name = !string.IsNullOrWhiteSpace(artistName) ? artistName : "Načítám..."
            };
            CurrentView = "Artist";
            IsArtistLoading = true;
            StatusMessage = $"Načítám interpreta {artistName ?? artistId}...";
        });

        try
        {
            var details = await _ytService.GetArtistDetailsAsync(artistId, artistName);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (details != null)
                {
                    CurrentArtist = details;
                    OnPropertyChanged(nameof(HasArtistAlbums));
                    OnPropertyChanged(nameof(HasArtistSingles));
                    OnPropertyChanged(nameof(HasArtistRelatedArtists));
                    OnPropertyChanged(nameof(HasArtistFeaturedPlaylists));
                    StatusMessage = $"Zobrazen interpret: {details.Name}";
                }
                else
                {
                    StatusMessage = "Nepodařilo se načíst informace o interpretovi.";
                }
                IsArtistLoading = false;
            });
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = $"Chyba při načítání interpreta: {ex.Message}";
                IsArtistLoading = false;
            });
        }
    }

    [RelayCommand]
    public async Task PlayArtistSongItemAsync(SongModel? song)
    {
        if (song == null || CurrentArtist == null || CurrentArtist.TopSongs.Count == 0)
        {
            await PlaySongAsync(song);
            return;
        }

        PlaybackQueue.Clear();
        _originalQueue.Clear();
        int startIndex = 0;
        for (int i = 0; i < CurrentArtist.TopSongs.Count; i++)
        {
            var s = CurrentArtist.TopSongs[i];
            PlaybackQueue.Add(s);
            _originalQueue.Add(s);
            if (s.VideoId == song.VideoId) startIndex = i;
        }

        CurrentQueueIndex = startIndex;
        IsShuffle = false;
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task PlayArtistTopSongsAsync()
    {
        if (CurrentArtist == null || CurrentArtist.TopSongs.Count == 0) return;

        PlaybackQueue.Clear();
        _originalQueue.Clear();

        foreach (var song in CurrentArtist.TopSongs)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }

        CurrentQueueIndex = 0;
        IsShuffle = false;
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task ShuffleArtistSongsAsync()
    {
        if (CurrentArtist == null || CurrentArtist.TopSongs.Count == 0) return;

        PlaybackQueue.Clear();
        _originalQueue.Clear();

        foreach (var song in CurrentArtist.TopSongs)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }

        CurrentQueueIndex = 0;
        IsShuffle = true;
        ApplyShuffle();
        await PlayQueueCurrentSongAsync();
    }

    private void LoadRecentSearchQueries()
    {
        try
        {
            var saved = Preferences.Default.Get("RecentSearchQueries", new List<string>());
            _recentSearchQueries.Clear();
            if (saved != null)
            {
                foreach (var item in saved.Where(s => !string.IsNullOrWhiteSpace(s)).Take(MaxRecentSearches))
                {
                    if (!_recentSearchQueries.Any(x => string.Equals(x, item, StringComparison.OrdinalIgnoreCase)))
                    {
                        _recentSearchQueries.Add(item.Trim());
                    }
                }
            }
        }
        catch { }
    }

    public void RecordRecentSearch(string? query)
    {
        string trimmed = query?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed)) return;

        _recentSearchQueries.RemoveAll(x => string.Equals(x, trimmed, StringComparison.OrdinalIgnoreCase));
        _recentSearchQueries.Insert(0, trimmed);
        if (_recentSearchQueries.Count > MaxRecentSearches)
        {
            _recentSearchQueries.RemoveRange(MaxRecentSearches, _recentSearchQueries.Count - MaxRecentSearches);
        }

        try
        {
            Preferences.Default.Set("RecentSearchQueries", _recentSearchQueries.ToList());
        }
        catch { }
    }

    public async Task<int> UpdateSearchSuggestionsAsync(string? query, System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            string trimmed = query?.Trim() ?? string.Empty;
            var merged = new List<SearchSuggestionModel>();
            var seenQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrEmpty(trimmed))
            {
                foreach (var recent in _recentSearchQueries.Take(6))
                {
                    if (seenQueries.Add(recent))
                    {
                        merged.Add(new SearchSuggestionModel
                        {
                            Kind = SearchSuggestionKind.History,
                            QueryText = recent,
                            Title = recent
                        });
                    }
                }
            }
            else
            {
                // Okamžitě předřadit až 2 odpovídající položky z nedávného vyhledávání
                foreach (var recent in _recentSearchQueries
                    .Where(r => r.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                    .Take(2))
                {
                    if (seenQueries.Add(recent))
                    {
                        merged.Add(new SearchSuggestionModel
                        {
                            Kind = SearchSuggestionKind.History,
                            QueryText = recent,
                            Title = recent
                        });
                    }
                }
            }

            // Dotázat YouTube Music / Google našeptávač (u prázdného pole jen pokud jsme přihlášeni pro historii z účtu)
            if (!string.IsNullOrEmpty(trimmed) || IsLoggedIn)
            {
                List<SearchSuggestionModel> remote;
                try
                {
                    remote = await _ytService.GetSearchSuggestionsAsync(trimmed, cancellationToken);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[UpdateSearchSuggestions] GetSearchSuggestionsAsync error: {ex.GetType().Name}: {ex.Message}");
                    remote = new List<SearchSuggestionModel>();
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    return SearchSuggestions.Count;
                }

                foreach (var item in remote)
                {
                    if (item == null) continue;
                    try
                    {
                        if (item.Kind == SearchSuggestionKind.Query || item.Kind == SearchSuggestionKind.History)
                        {
                            if (seenQueries.Add(item.QueryText ?? string.Empty))
                            {
                                merged.Add(item);
                            }
                        }
                        else
                        {
                            merged.Add(item);
                        }

                        if (merged.Count >= 10) break;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[UpdateSearchSuggestions] Item processing error: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return SearchSuggestions.Count;
            }

            try
            {
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    SearchSuggestions.Clear();
                    foreach (var item in merged)
                    {
                        SearchSuggestions.Add(item);
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UpdateSearchSuggestions] MainThread invoke error: {ex.GetType().Name}: {ex.Message}");
            }

            return merged.Count;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UpdateSearchSuggestions] UNHANDLED: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            return 0;
        }
    }

    [RelayCommand]
    private async Task PerformSearchAsync()
    {
        await PerformSearchInternalAsync(recordHistory: true);
    }

    private async Task PerformSearchInternalAsync(bool recordHistory)
    {
        if (string.IsNullOrWhiteSpace(SearchQuery)) return;

        string query = SearchQuery.Trim();
        _lastNavigatedSearchQuery = query;
        if (recordHistory)
        {
            RecordRecentSearch(query);
        }

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (recordHistory && CurrentView != "Search")
            {
                PushCurrentToBackStack();
            }
            CurrentView = "Search";
        });

        IsBusy = true;
        StatusMessage = $"Vyhledávám: {query}...";

        MainThread.BeginInvokeOnMainThread(() =>
        {
            SearchResults.Clear();
            SearchResultsAlbums.Clear();
            SearchResultsArtists.Clear();
            SearchResultsPlaylists.Clear();
            HasSongResults = false;
            HasAlbumResults = false;
            HasArtistResults = false;
            HasPlaylistResults = false;
        });

        try
        {
            await _ytService.EnsureInitializedAsync();

            bool isAll = string.Equals(SelectedSearchFilter, "Vše", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(SelectedSearchFilter, "Vse", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(SelectedSearchFilter, "All", StringComparison.OrdinalIgnoreCase);

            var songTask = (isAll || string.Equals(SelectedSearchFilter, "Skladby", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedSearchFilter, "Songs", StringComparison.OrdinalIgnoreCase))
                ? _ytService.SearchSongsAsync(query)
                : Task.FromResult(new List<SongModel>());

            var albumTask = (isAll || string.Equals(SelectedSearchFilter, "Alba", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedSearchFilter, "Albums", StringComparison.OrdinalIgnoreCase))
                ? _ytService.SearchAlbumsAsync(query)
                : Task.FromResult(new List<AlbumModel>());

            var artistTask = (isAll || string.Equals(SelectedSearchFilter, "Interpreti", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedSearchFilter, "Artists", StringComparison.OrdinalIgnoreCase))
                ? _ytService.SearchArtistsAsync(query)
                : Task.FromResult(new List<ArtistModel>());

            var playlistTask = (isAll || string.Equals(SelectedSearchFilter, "Playlisty", StringComparison.OrdinalIgnoreCase) || string.Equals(SelectedSearchFilter, "Playlists", StringComparison.OrdinalIgnoreCase))
                ? _ytService.SearchPlaylistsAsync(query)
                : Task.FromResult(new List<PlaylistModel>());

            await Task.WhenAll(songTask, albumTask, artistTask, playlistTask);

            var songs = await songTask;
            var albums = await albumTask;
            var artists = await artistTask;
            var playlists = await playlistTask;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                SearchResults.Clear();
                foreach (var song in songs) SearchResults.Add(song);
                HasSongResults = SearchResults.Count > 0;

                SearchResultsAlbums.Clear();
                foreach (var alb in albums) SearchResultsAlbums.Add(alb);
                HasAlbumResults = SearchResultsAlbums.Count > 0;

                SearchResultsArtists.Clear();
                foreach (var art in artists) SearchResultsArtists.Add(art);
                HasArtistResults = SearchResultsArtists.Count > 0;

                SearchResultsPlaylists.Clear();
                foreach (var pl in playlists) SearchResultsPlaylists.Add(pl);
                HasPlaylistResults = SearchResultsPlaylists.Count > 0;

                HasSearched = true;
                OnPropertyChanged(nameof(IsSearchResultsEmpty));
                StatusMessage = $"Hledání dokončeno 🎶.";
                IsBusy = false;
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PerformSearchAsync Error]: {ex}");
            MainThread.BeginInvokeOnMainThread(() =>
            {
                HasSearched = true;
                OnPropertyChanged(nameof(IsSearchResultsEmpty));
                StatusMessage = $"Chyba při vyhledávání: {ex.Message}";
                IsBusy = false;
            });
        }
    }

    [RelayCommand]
    public async Task PlaySongAsync(SongModel? song)
    {
        if (song == null) return;

        PlaybackQueue.Clear();
        PlaybackQueue.Add(song);
        CurrentQueueIndex = 0;

        _originalQueue.Clear();
        _originalQueue.Add(song);
        IsShuffle = false;

        await PlayQueueCurrentSongAsync();
    }

    public void UpdateEditablePlaylists()
    {
        EditablePlaylists.Clear();
        foreach (var p in LibraryPlaylists)
        {
            bool isEditable = p.CanEdit || 
                _ytService.IsUserCreator(p.Creator) || 
                (!string.IsNullOrEmpty(UserProfileName) && 
                 UserProfileName != "Nepřihlášen" && 
                 UserProfileName != "Můj účet" && 
                 (string.Equals(p.Creator, UserProfileName, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(p.Creator, UserProfileName.TrimStart('@'), StringComparison.OrdinalIgnoreCase)));

            if (!isEditable && !string.IsNullOrEmpty(p.Creator))
            {
                if (p.Creator.Equals("Vy", StringComparison.OrdinalIgnoreCase) ||
                    p.Creator.Equals("You", StringComparison.OrdinalIgnoreCase) ||
                    p.Creator.Equals("Já", StringComparison.OrdinalIgnoreCase) ||
                    p.Creator.Equals("Me", StringComparison.OrdinalIgnoreCase))
                {
                    isEditable = true;
                }
            }

            if (isEditable)
            {
                p.CanEdit = true;
                EditablePlaylists.Add(p);
            }
        }

        // Pokud stále nemáme žádný upravitelný playlist, ale knihovna má uživatelské playlisty (neoficiální, ne-rádia, ne-alba)
        if (EditablePlaylists.Count == 0)
        {
            foreach (var p in LibraryPlaylists.Where(p => 
                !p.Id.StartsWith("OLAK") && 
                !p.Id.StartsWith("RD") && 
                !p.Id.StartsWith("MPREb_") && 
                !string.Equals(p.Creator, "YouTube Music", StringComparison.OrdinalIgnoreCase)))
            {
                p.CanEdit = true;
                EditablePlaylists.Add(p);
            }
        }
    }

    public async Task RefreshEditablePlaylistsAsync(string? videoId = null)
    {
        try
        {
            List<PlaylistModel> options = new();
            if (!string.IsNullOrEmpty(videoId))
            {
                options = await _ytService.GetAddToPlaylistOptionsAsync(videoId);
            }

            if (options.Count > 0)
            {
                foreach (var opt in options)
                {
                    var existing = LibraryPlaylists.FirstOrDefault(p => p.Id == opt.Id);
                    if (existing != null)
                    {
                        existing.CanEdit = true;
                    }
                    else
                    {
                        LibraryPlaylists.Add(opt);
                    }
                }
            }
            else if (LibraryPlaylists.Count == 0)
            {
                var libraryPlaylists = await _ytService.GetLibraryPlaylistsAsync();
                foreach (var p in libraryPlaylists)
                {
                    if (!LibraryPlaylists.Any(x => x.Id == p.Id))
                    {
                        LibraryPlaylists.Add(p);
                    }
                }
            }

            UpdateEditablePlaylists();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Chyba při obnově upravitelných playlistů: {ex.Message}");
        }
    }

    public async Task<PlaylistModel?> CreatePlaylistAsync(string title, string description = "")
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        StatusMessage = $"Vytvářím playlist '{title}' na YouTube Music...";
        try
        {
            string? playlistId = await _ytService.CreatePlaylistAsync(title, description);
            if (!string.IsNullOrEmpty(playlistId))
            {
                var newPlaylist = new PlaylistModel
                {
                    Id = playlistId,
                    Title = title,
                    Description = description,
                    Creator = !string.IsNullOrEmpty(UserProfileName) && UserProfileName != "Nepřihlášen" && UserProfileName != "Můj účet" ? UserProfileName : "Vy",
                    CanEdit = true,
                    SongCount = 0
                };

                if (MainThread.IsMainThread)
                {
                    LibraryPlaylists.Insert(0, newPlaylist);
                    UpdateEditablePlaylists();
                }
                else
                {
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        LibraryPlaylists.Insert(0, newPlaylist);
                        UpdateEditablePlaylists();
                    });
                }

                StatusMessage = $"Playlist '{title}' byl úspěšně vytvořen na YouTube Music.";
                _ = Task.Run(RefreshLibrarySilentlyAsync);
                return newPlaylist;
            }
            else
            {
                StatusMessage = "Vytvoření playlistu na YouTube Music se nezdařilo.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Chyba při vytváření playlistu: {ex.Message}";
        }
        return null;
    }

    [RelayCommand]
    public async Task OpenPlaylistAsync(object? param)
    {
        PlaylistModel? playlist = null;
        if (param is PlaylistModel pm)
        {
            playlist = pm;
        }

        if (playlist == null) return;

        await OpenPlaylistInternalAsync(playlist, recordHistory: true);
    }

    private async Task OpenPlaylistInternalAsync(PlaylistModel playlist, bool recordHistory)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            bool isSamePlaylist = CurrentView == "Playlist"
                && CurrentPlaylist != null
                && string.Equals(CurrentPlaylist.Id, playlist.Id, StringComparison.Ordinal);

            if (recordHistory && !isSamePlaylist)
            {
                PushCurrentToBackStack();
            }

            CurrentView = "Playlist";
            CurrentPlaylist = playlist;
            CurrentPlaylistSongs.Clear();
            IsPlaylistLoading = true;
            StatusMessage = $"Načítám playlist {playlist.Title}...";
        });

        try
        {
            var details = await _ytService.GetPlaylistDetailsAsync(playlist.Id);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    if (details != null)
                    {
                        if (details.Playlist != null)
                        {
                            if (!string.IsNullOrWhiteSpace(details.Playlist.Title)) playlist.Title = details.Playlist.Title;
                            if (!string.IsNullOrWhiteSpace(details.Playlist.ThumbnailUrl)) playlist.ThumbnailUrl = details.Playlist.ThumbnailUrl;
                            if (!string.IsNullOrWhiteSpace(details.Playlist.Creator)) playlist.Creator = details.Playlist.Creator;
                            playlist.SongCount = details.Songs.Count;
                            playlist.Description = details.Playlist.Description;
                            playlist.CanEdit = details.Playlist.CanEdit;
                            playlist.IsCollaborative = details.Playlist.IsCollaborative;
                        }

                        CurrentPlaylistSongs.Clear();
                        foreach (var song in details.Songs)
                        {
                            CurrentPlaylistSongs.Add(song);
                        }

                        UpdateEditablePlaylists();
                        StatusMessage = $"Playlist '{playlist.Title}' načten ({CurrentPlaylistSongs.Count} skladeb).";
                    }
                    else
                    {
                        StatusMessage = $"Playlist '{playlist.Title}' se nepodařilo načíst.";
                    }
                }
                catch (Exception ex)
                {
                    CrashLoggerService.LogCrash(ex, "OpenPlaylistAsync.UIUpdate");
                    StatusMessage = $"Chyba při zobrazení skladeb: {ex.Message}";
                }
            });
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = $"Chyba při načítání playlistu: {ex.Message}";
            });
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                IsPlaylistLoading = false;
            });
        }
    }

    [RelayCommand]
    public void ClosePlaylist()
    {
        if (_backStack.Count > 0)
        {
            GoBack();
        }
        else
        {
            CurrentView = "Library";
            UpdateNavigationHistoryState();
        }
    }

    [RelayCommand]
    public async Task PlayCurrentPlaylistAsync()
    {
        if (CurrentPlaylistSongs.Count == 0) return;

        PlaybackQueue.Clear();
        _originalQueue.Clear();
        foreach (var song in CurrentPlaylistSongs)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }
        CurrentQueueIndex = 0;
        if (IsShuffle)
        {
            ApplyShuffle();
        }
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task ShuffleCurrentPlaylistAsync()
    {
        if (CurrentPlaylistSongs.Count == 0) return;

        PlaybackQueue.Clear();
        _originalQueue.Clear();
        foreach (var song in CurrentPlaylistSongs)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }
        IsShuffle = true;
        ApplyShuffle();
        CurrentQueueIndex = 0;
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task RemoveSongFromCurrentPlaylistAsync(SongModel? song)
    {
        if (CurrentPlaylist == null || song == null || !CurrentPlaylist.CanEdit) return;

        bool removed = CurrentPlaylistSongs.Remove(song);
        if (removed)
        {
            CurrentPlaylist.SongCount = CurrentPlaylistSongs.Count;
            StatusMessage = $"Odebírám skladbu '{song.Title}' z YouTube Music...";
            bool success = await _ytService.RemoveSongFromPlaylistAsync(CurrentPlaylist.Id, song.SetVideoId, song.VideoId);
            if (success)
            {
                StatusMessage = $"Skladba '{song.Title}' byla úspěšně odebrána z playlistu.";
                _ = Task.Run(RefreshLibrarySilentlyAsync);
            }
            else
            {
                StatusMessage = "Chyba při odebírání skladby na serveru YouTube Music.";
            }
        }
    }

    [RelayCommand]
    public async Task MoveSongUpAsync(SongModel? song)
    {
        if (CurrentPlaylist == null || song == null || !CurrentPlaylist.CanEdit) return;

        int index = CurrentPlaylistSongs.IndexOf(song);
        if (index <= 0) return;

        var precedingSong = CurrentPlaylistSongs[index - 1];
        CurrentPlaylistSongs.Move(index, index - 1);

        StatusMessage = $"Ukládám pořadí skladby '{song.Title}'...";
        bool success = await _ytService.MoveSongInPlaylistAsync(CurrentPlaylist.Id, song.SetVideoId ?? "", precedingSong.SetVideoId, null);
        if (success)
        {
            StatusMessage = $"Skladba '{song.Title}' posunuta nahoru.";
        }
        else
        {
            StatusMessage = "Změna pořadí se nemusela uložit na serveru.";
        }
    }

    [RelayCommand]
    public async Task MoveSongDownAsync(SongModel? song)
    {
        if (CurrentPlaylist == null || song == null || !CurrentPlaylist.CanEdit) return;

        int index = CurrentPlaylistSongs.IndexOf(song);
        if (index < 0 || index >= CurrentPlaylistSongs.Count - 1) return;

        var followingSong = CurrentPlaylistSongs[index + 1];
        CurrentPlaylistSongs.Move(index, index + 1);

        StatusMessage = $"Ukládám pořadí skladby '{song.Title}'...";
        bool success = await _ytService.MoveSongInPlaylistAsync(CurrentPlaylist.Id, song.SetVideoId ?? "", null, followingSong.SetVideoId);
        if (success)
        {
            StatusMessage = $"Skladba '{song.Title}' posunuta dolů.";
        }
        else
        {
            StatusMessage = "Změna pořadí se nemusela uložit na serveru.";
        }
    }

    [RelayCommand]
    public async Task AddSongToCurrentPlaylistAsync(SongModel? song)
    {
        if (CurrentPlaylist == null || song == null || !CurrentPlaylist.CanEdit) return;

        // Kontrola, zda už skladba v playlistu není
        if (CurrentPlaylistSongs.Any(s => s.VideoId == song.VideoId))
        {
            StatusMessage = $"Skladba '{song.Title}' se v playlistu již nachází.";
            return;
        }

        StatusMessage = $"Přidávám '{song.Title}' do playlistu '{CurrentPlaylist.Title}'...";
        bool success = await _ytService.AddSongToPlaylistAsync(CurrentPlaylist.Id, song.VideoId);
        if (success)
        {
            CurrentPlaylistSongs.Add(song);
            CurrentPlaylist.SongCount = CurrentPlaylistSongs.Count;
            StatusMessage = $"Skladba '{song.Title}' byla úspěšně přidána do playlistu.";
            _ = Task.Run(RefreshLibrarySilentlyAsync);
        }
        else
        {
            StatusMessage = "Chyba: Nepodařilo se přidat skladbu do playlistu.";
        }
    }

    public async Task<(bool Success, bool IsDuplicate, string Message)> AddSongToPlaylistAsync(PlaylistModel playlist, SongModel song)
    {
        if (playlist == null || song == null) return (false, false, "Neplatný požadavek.");

        // Kontrola, zda už skladba v playlistu není
        bool isDuplicate = false;
        if (CurrentPlaylist?.Id == playlist.Id && CurrentPlaylistSongs.Count > 0)
        {
            isDuplicate = CurrentPlaylistSongs.Any(s => s.VideoId == song.VideoId);
        }
        else
        {
            try
            {
                StatusMessage = $"Ověřuji skladby v playlistu '{playlist.Title}'...";
                var existing = await _ytService.GetPlaylistSongsAsync(playlist.Id);
                if (existing != null && existing.Any(s => s.VideoId == song.VideoId))
                {
                    isDuplicate = true;
                }
            }
            catch { }
        }

        if (isDuplicate)
        {
            string dupMsg = $"Skladba '{song.Title}' se v playlistu '{playlist.Title}' již nachází.";
            StatusMessage = dupMsg;
            return (false, true, dupMsg);
        }

        playlist.CanEdit = true;
        StatusMessage = $"Přidávám '{song.Title}' do playlistu '{playlist.Title}'...";
        bool success = await _ytService.AddSongToPlaylistAsync(playlist.Id, song.VideoId);
        if (success)
        {
            playlist.SongCount++;
            if (CurrentPlaylist?.Id == playlist.Id)
            {
                CurrentPlaylistSongs.Add(song);
            }
            string okMsg = $"Skladba '{song.Title}' byla přidána do '{playlist.Title}'.";
            StatusMessage = okMsg;
            _ = Task.Run(RefreshLibrarySilentlyAsync);
            return (true, false, okMsg);
        }
        else
        {
            string errMsg = "Chyba: Nepodařilo se přidat skladbu do playlistu na YouTube Music.";
            StatusMessage = errMsg;
            return (false, false, errMsg);
        }
    }

    [RelayCommand]
    public async Task SearchSongsToAddToPlaylistAsync(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return;

        IsSearchingSongsToAdd = true;
        try
        {
            var results = await _ytService.SearchSongsAsync(query);
            PlaylistSearchResults.Clear();
            foreach (var r in results.Take(15))
            {
                PlaylistSearchResults.Add(r);
            }
        }
        catch { }
        finally
        {
            IsSearchingSongsToAdd = false;
        }
    }

    [RelayCommand]
    public async Task OpenAlbumAsync(AlbumModel? album)
    {
        if (album == null || string.IsNullOrWhiteSpace(album.Id)) return;

        var albumAsPlaylist = new PlaylistModel
        {
            Id = album.Id,
            Title = album.Title,
            Creator = album.ReleaseYear > 0 ? $"{album.ArtistName} • {album.ReleaseYear}" : album.ArtistName,
            ThumbnailUrl = album.ThumbnailUrl,
            CanEdit = false
        };

        await OpenPlaylistAsync(albumAsPlaylist);
    }

    [RelayCommand]
    public async Task PlayPlaylistSongItemAsync(SongModel? song)
    {
        if (song == null || CurrentPlaylistSongs.Count == 0)
        {
            await PlaySongAsync(song);
            return;
        }

        PlaybackQueue.Clear();
        _originalQueue.Clear();
        int startIndex = 0;
        for (int i = 0; i < CurrentPlaylistSongs.Count; i++)
        {
            var s = CurrentPlaylistSongs[i];
            PlaybackQueue.Add(s);
            _originalQueue.Add(s);
            if (!string.IsNullOrEmpty(song.SetVideoId) ? s.SetVideoId == song.SetVideoId : s.VideoId == song.VideoId)
            {
                startIndex = i;
            }
        }

        CurrentQueueIndex = startIndex;
        IsShuffle = false;
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task PlayPlaylistAsync(PlaylistModel? playlist)
    {
        if (playlist == null) return;

        IsBusy = true;
        StatusMessage = $"Načítám skladby z playlistu: {playlist.Title}...";

        var songs = await _ytService.GetPlaylistSongsAsync(playlist.Id);
        if (songs.Count > 0)
        {
            PlaybackQueue.Clear();
            _originalQueue.Clear();
            foreach (var song in songs)
            {
                PlaybackQueue.Add(song);
                _originalQueue.Add(song);
            }
            CurrentQueueIndex = 0;
            if (IsShuffle)
            {
                ApplyShuffle();
            }
            await PlayQueueCurrentSongAsync();
        }
        else
        {
            StatusMessage = "Playlist neobsahuje žádné skladby.";
        }
        IsBusy = false;
    }

    [RelayCommand]
    public async Task PlayAlbumAsync(AlbumModel? album)
    {
        if (album == null) return;

        IsBusy = true;
        StatusMessage = $"Načítám skladby z alba: {album.Title}...";

        var songs = await _ytService.GetAlbumSongsAsync(album.Id);
        if (songs.Count > 0)
        {
            PlaybackQueue.Clear();
            _originalQueue.Clear();
            foreach (var song in songs)
            {
                PlaybackQueue.Add(song);
                _originalQueue.Add(song);
            }
            CurrentQueueIndex = 0;
            if (IsShuffle)
            {
                ApplyShuffle();
            }
            await PlayQueueCurrentSongAsync();
        }
        else
        {
            StatusMessage = "Album neobsahuje žádné skladby.";
        }
        IsBusy = false;
    }

    [RelayCommand]
    private async Task PlayPauseAsync()
    {
        if (CurrentSong == null) return;

        if (_isRestoredSessionPending)
        {
            _isRestoredSessionPending = false;
            await PlayQueueCurrentSongAsync(seekToSeconds: _restoredPositionSeconds);
            return;
        }

        if (IsCasting)
        {
            if (IsPlaying)
            {
                await _castService.PauseAsync();
                IsPlaying = false;
                _telemetryService.OnPaused(PositionSeconds);
                _recapStatsService.OnPlaybackStateChanged(false);
                _audioService.UpdateMediaPlaybackStatus(false);
                SavePlaybackSession();
            }
            else
            {
                await _castService.PlayAsync();
                IsPlaying = true;
                _telemetryService.OnResumed(PositionSeconds);
                _recapStatsService.OnPlaybackStateChanged(true);
                _audioService.UpdateMediaPlaybackStatus(true);
            }
            _loungeReceiver.UpdateLocalState(CurrentSong, IsPlaying, PositionSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true);
            return;
        }

        if (IsPlaying)
        {
            _audioService.Pause();
            SavePlaybackSession();
        }
        else
        {
            _audioService.Play();
        }
    }

    [RelayCommand]
    public async Task PlayNextSongAsync()
    {
        if (PlaybackQueue.Count == 0) return;

        if (CurrentQueueIndex + 1 < PlaybackQueue.Count)
        {
            CurrentQueueIndex++;
            await PlayQueueCurrentSongAsync();
        }
        else if (RepeatMode == 1) // Repeat Queue
        {
            CurrentQueueIndex = 0;
            await PlayQueueCurrentSongAsync();
        }
        else if (IsAutoplayEnabled && CurrentSong != null)
        {
            // Autoplay: Nekonečné rádio 🎶
            StatusMessage = "Nekonečné rádio 🎶: Načítám další skladby...";
            try
            {
                var nextSongs = await _ytService.GetUpNextRadioAsync(CurrentSong.VideoId);
                if (nextSongs != null && nextSongs.Count > 0)
                {
                    int added = 0;
                    foreach (var s in nextSongs)
                    {
                        if (!PlaybackQueue.Any(q => q.VideoId == s.VideoId))
                        {
                            PlaybackQueue.Add(s);
                            _originalQueue.Add(s);
                            added++;
                        }
                    }
                    if (added > 0 && CurrentQueueIndex + 1 < PlaybackQueue.Count)
                    {
                        CurrentQueueIndex++;
                        await PlayQueueCurrentSongAsync();
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                VmLog($"Autoplay failed: {ex.Message}");
            }
            StatusMessage = "Konec fronty přehrávání.";
        }
        else
        {
            StatusMessage = "Konec fronty přehrávání.";
        }
    }

    [RelayCommand]
    public async Task PlayPreviousSongAsync()
    {
        if (PlaybackQueue.Count == 0) return;

        if (PositionSeconds > 3)
        {
            await PlayQueueCurrentSongAsync();
            return;
        }

        if (CurrentQueueIndex - 1 >= 0)
        {
            CurrentQueueIndex--;
            await PlayQueueCurrentSongAsync();
        }
        else if (RepeatMode == 1) // Repeat Queue
        {
            CurrentQueueIndex = PlaybackQueue.Count - 1;
            await PlayQueueCurrentSongAsync();
        }
        else
        {
            await PlayQueueCurrentSongAsync();
        }
    }

    private void EnsureInfiniteQueue(string videoId)
    {
        if (PlaybackQueue.Count - CurrentQueueIndex <= 3)
        {
            _ = Task.Run(async () =>
            {
                var upNext = await _ytService.GetUpNextRadioAsync(videoId);
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    foreach (var nextSong in upNext)
                    {
                        if (!_originalQueue.Any(s => s.VideoId == nextSong.VideoId))
                        {
                            PlaybackQueue.Add(nextSong);
                            _originalQueue.Add(nextSong);
                        }
                    }
                });
            });
        }
    }

    private void TriggerPrefetchNextSong()
    {
        _prefetchCts?.Cancel();
        _prefetchCts = new System.Threading.CancellationTokenSource();
        var ct = _prefetchCts.Token;

        var candidates = new List<SongModel>();
        for (int offset = 1; offset <= 2; offset++)
        {
            int idx = CurrentQueueIndex + offset;
            if (idx >= 0 && idx < PlaybackQueue.Count)
            {
                var s = PlaybackQueue[idx];
                if (!string.IsNullOrWhiteSpace(s.VideoId) && !_audioService.TryGetCachedAudio(s.VideoId, out _))
                {
                    candidates.Add(s);
                }
            }
        }
        if (candidates.Count == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, ct);
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (ct.IsCancellationRequested) return;
                    var target = candidates[i];
                    var nextUrl = await _ytService.GetAudioStreamUrlAsync(target.VideoId, $"{target.Title} {target.Artist}");
                    if (string.IsNullOrEmpty(nextUrl) || ct.IsCancellationRequested) continue;

                    // První následující skladbu stáhneme do diskové cache (0 ms přepnutí); u druhé stačí přednačíst URL
                    if (i == 0)
                    {
                        await _audioService.PrefetchSongAsync(target.VideoId, nextUrl, ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                VmLog($"[Prefetch] Chyba při přednačítání: {ex.Message}");
            }
        }, ct);
    }

    private async Task PlayQueueCurrentSongAsync(double seekToSeconds = 0)
    {
        // KRITICKÉ: Všechny aktualizace ObservableProperty / ObservableCollection musí běžet na UI vlákně (prevence 0x8001010E z telefonu)
        if (!MainThread.IsMainThread)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                try
                {
                    await PlayQueueCurrentSongAsync(seekToSeconds);
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            await tcs.Task;
            return;
        }

        if (CurrentQueueIndex < 0 || CurrentQueueIndex >= PlaybackQueue.Count) return;

        _isRestoredSessionPending = false;
        _lastPositionTextSec = -1;
        _lastDurationTextSec = -1;

        // Stop current playback
        _audioService.Stop();

        // Cancel previous download & prefetch
        _downloadCts?.Cancel();
        _downloadCts = new System.Threading.CancellationTokenSource();
        var token = _downloadCts.Token;

        var song = PlaybackQueue[CurrentQueueIndex];
        CurrentSong = song;
        SelectedQueueSong = song;
        IsCurrentSongLiked = song.IsLiked;
        IsBusy = true;
        StatusMessage = $"Příprava: {song.Title}...";

        // Reset position display
        PositionSeconds = seekToSeconds > 0 ? seekToSeconds : 0;
        DurationSeconds = 0;
        PositionText = seekToSeconds > 0 ? TimeSpan.FromSeconds(seekToSeconds).ToString(@"m\:ss") : "0:00";
        DurationText = "0:00";

        // Reset or reload lyrics
        LyricsLines.Clear();
        CurrentLyricLine = null;
        HasLyrics = false;
        if (IsKaraokeMode)
        {
            _ = Task.Run(LoadLyricsForCurrentSongAsync);
        }

        try
        {
            // 0. GOOGLE CAST PATH: Pokud odesíláme na Chromecast / TV / Nest reproduktor
            if (IsCasting && _castService.IsConnected)
            {
                StatusMessage = $"Odesílám na {ConnectedCastDeviceName}: {song.Title}...";
                EnsureInfiniteQueue(song.VideoId);

                string? castLocalFile = null;
                string? castDirectUrl = null;

                if (!_castService.IsUsingYouTubeMdx)
                {
                    // Pro Google Nest / Home reproduktory připravíme spolehlivý LAN .aac stream z AudioCache
                    if (_audioService.TryGetCachedAudio(song.VideoId, out var existingCache))
                    {
                        castLocalFile = existingCache;
                    }
                    else
                    {
                        await _ytService.EnsureInitializedAsync();
                        castDirectUrl = await _ytService.GetAudioStreamUrlAsync(song.VideoId, $"{song.Title} {song.Artist}");
                        if (!string.IsNullOrWhiteSpace(castDirectUrl))
                        {
                            await _audioService.PrefetchSongAsync(song.VideoId, castDirectUrl, token);
                            if (_audioService.TryGetCachedAudio(song.VideoId, out var newlyCached))
                            {
                                castLocalFile = newlyCached;
                            }
                        }
                    }
                }

                bool castOk = await _castService.PlaySongAsync(
                    song,
                    PlaybackQueue.ToList(),
                    CurrentQueueIndex,
                    localCachedAudioFile: castLocalFile,
                    directStreamUrl: castDirectUrl,
                    startPositionSeconds: seekToSeconds);

                if (castOk)
                {
                    IsPlaying = true;
                    _audioService.UpdateMediaPlaybackStatus(true);
                    _lastMelodiumReportedVideoId = song.VideoId;
                    _telemetryService.StartTrackSession(song, seekToSeconds, DurationSeconds);
                    _recapStatsService.StartTrack(song);
                    _loungeReceiver.UpdateLocalState(song, true, seekToSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true);
                    StatusMessage = $"📺 {ConnectedCastDeviceName}: {song.Title}";
                    TriggerPrefetchNextSong();
                }
                else
                {
                    StatusMessage = $"Nepodařilo se přehrát na {ConnectedCastDeviceName}.";
                }
                return;
            }

            // 1. FAST PATH: Okamžité přehrání z lokální diskové mezipaměti (0ms čekání na síť)
            if (_audioService.TryGetCachedAudio(song.VideoId, out var cachedPath))
            {
                VmLog($"[FAST PATH] Přehrávám přímo z diskové cache: {cachedPath}");
                StatusMessage = $"▶ {song.Title}";

                EnsureInfiniteQueue(song.VideoId);

                await _audioService.PlayFileAsync(cachedPath, msg =>
                {
                    MainThread.BeginInvokeOnMainThread(() => StatusMessage = $"{song.Title} — {msg}");
                });

                // Započítat přehrání i při startu z lokální diskové cache (Google Recap/Historie + lokální Melodium Recap)
                _lastMelodiumReportedVideoId = song.VideoId;
                _telemetryService.StartTrackSession(song, seekToSeconds, DurationSeconds);
                _recapStatsService.StartTrack(song);
                _loungeReceiver.UpdateLocalState(song, true, seekToSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true, currentIndex: CurrentQueueIndex);

                if (seekToSeconds > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(350);
                        MainThread.BeginInvokeOnMainThread(() => SeekTo(TimeSpan.FromSeconds(seekToSeconds)));
                    });
                }

                TriggerPrefetchNextSong();
                return;
            }

            // 2. NETWORK PATH: Získat stream URL a stáhnout/demuxovat do trvalé mezipaměti
            StatusMessage = $"[1/3] Získávám audio stream: {song.Title}...";
            VmLog($"Getting stream URL for videoId={song.VideoId}");

            await _ytService.EnsureInitializedAsync();
            var streamUrl = await _ytService.GetAudioStreamUrlAsync(song.VideoId, $"{song.Title} {song.Artist}");
            token.ThrowIfCancellationRequested();

            EnsureInfiniteQueue(song.VideoId);

            VmLog($"Stream URL result: {(streamUrl == null ? "NULL" : $"length={streamUrl.Length}")}");
            if (!string.IsNullOrEmpty(streamUrl))
            {
                StatusMessage = $"[2/3] Načítám: {song.Title}...";

                await _audioService.PlayFromUrlAsync(streamUrl, token, msg =>
                {
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        StatusMessage = $"{song.Title} — {msg}";
                    });
                }, videoId: song.VideoId);

                // Započítat přehrání do Google Recap/Historie a lokálního Melodium Recapu
                _lastMelodiumReportedVideoId = song.VideoId;
                _telemetryService.StartTrackSession(song, seekToSeconds, DurationSeconds);
                _recapStatsService.StartTrack(song);
                _loungeReceiver.UpdateLocalState(song, true, seekToSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true, currentIndex: CurrentQueueIndex);

                if (seekToSeconds > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(400);
                        MainThread.BeginInvokeOnMainThread(() => SeekTo(TimeSpan.FromSeconds(seekToSeconds)));
                    });
                }

                VmLog("PlayFromUrlAsync returned (přehrávání spuštěno).");

                MainThread.BeginInvokeOnMainThread(() =>
                {
                    StatusMessage = $"▶ {song.Title}";
                });

                // Spustit prefetch pro další skladbu ve frontě na pozadí
                TriggerPrefetchNextSong();
            }
            else
            {
                StatusMessage = "❌ Nepodařilo se získat audio stream.";
                VmLog("ERROR: streamUrl is null");
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Přehrávání přeskočeno.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"❌ Výjimka: {ex.GetType().Name}: {ex.Message}";
            VmLog($"EXCEPTION: {ex}");
        }
        finally
        {
            IsBusy = false;
        }
    }


    private static void VmLog(string message)
    {
        var msg = $"[{DateTime.Now:HH:mm:ss.fff}] [ViewModel] {message}\n";
        System.Diagnostics.Debug.WriteLine(msg);
#if DEBUG
        _ = Task.Run(() =>
        {
            try
            {
                var logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ytm_naudio_log.txt");
                System.IO.File.AppendAllText(logPath, msg);
            }
            catch { }
        });
#endif
    }

    public void SeekTo(TimeSpan position)
    {
        double oldPos = PositionSeconds;
        if (IsCasting && _castService.IsConnected)
        {
            _ = _castService.SeekAsync(position.TotalSeconds);
            PositionSeconds = position.TotalSeconds;
            PositionText = position.ToString(@"m\:ss");
        }
        else
        {
            _audioService.SeekTo(position);
        }
        _telemetryService.OnSeeked(oldPos, position.TotalSeconds);
        _discordRpcService?.UpdatePlaybackState(CurrentSong, IsPlaying, position.TotalSeconds, DurationSeconds);
        _loungeReceiver?.UpdateLocalState(CurrentSong, IsPlaying, position.TotalSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true);
    }

    #region Google Cast & YouTube Lounge Receiver Commands

    private CastTransportMode GetSelectedCastMode() => CastTransportModeIndex switch
    {
        1 => CastTransportMode.YouTubeMdx,
        2 => CastTransportMode.DefaultAudioReceiver,
        _ => CastTransportMode.Auto
    };

    [RelayCommand]
    public async Task ScanCastDevicesAsync()
    {
        if (IsCastScanning) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsCastScanning = true;
            CastStatusMessage = "Hledám Chromecast, Android TV a Google Nest v místní síti...";
        });

        try
        {
            var found = await _castService.DiscoverDevicesAsync(TimeSpan.FromSeconds(3.2));
            MainThread.BeginInvokeOnMainThread(() =>
            {
                // Zachovat případná ručně přidaná nebo připojená zařízení (deduplikace podle Id, ne jen IP,
                // protože Xbox může současně nabízet DLNA Audio i YouTube DIAL na stejné IP adrese)
                var manualOrConnected = CastDevices.Where(d => d.IsManual || d.IsConnected).ToList();
                CastDevices.Clear();
                foreach (var d in manualOrConnected)
                {
                    if (!found.Any(f => string.Equals(f.Id, d.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        CastDevices.Add(d);
                    }
                }
                foreach (var d in found)
                {
                    if (_castService.ConnectedDevice != null &&
                        string.Equals(_castService.ConnectedDevice.Id, d.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        d.IsConnected = true;
                    }
                    CastDevices.Add(d);
                }

                HasCastDevices = CastDevices.Count > 0;
                CastStatusMessage = HasCastDevices
                    ? $"Nalezeno {CastDevices.Count} zařízení (Cast / Xbox / DLNA / TV)."
                    : "Žádné zařízení nenalezeno v síti. Můžeš zadat 12místný TV kód z Xboxu / TV nebo ruční IP níže.";
            });
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                CastStatusMessage = $"Chyba hledání Cast zařízení: {ex.Message}";
            });
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() => IsCastScanning = false);
        }
    }

    [RelayCommand]
    public async Task PairXboxTvCodeAsync()
    {
        string raw = (XboxTvCodeInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsCastScanning = true;
            CastStatusMessage = "Páruji s Xboxem / TV přes TV kód...";
            StatusMessage = "Připojuji Xbox / TV přes YouTube Lounge...";
        });

        try
        {
            double handoffPosition = PositionSeconds;
            bool wasPlayingLocally = IsPlaying && CurrentSong != null;
            if (wasPlayingLocally) _audioService.Pause();

            var (ok, device, message) = await _castService.PairWithTvCodeAsync(raw);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                CastStatusMessage = message;
                if (device != null && !CastDevices.Any(d => string.Equals(d.Id, device.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    CastDevices.Insert(0, device);
                    HasCastDevices = true;
                }
                if (ok && device != null)
                {
                    IsCasting = true;
                    ConnectedCastDeviceName = device.FriendlyName;
                    XboxTvCodeInput = string.Empty;
                    StatusMessage = $"🎮 Připojeno k {device.FriendlyName} (YouTube Lounge)";
                }
                else
                {
                    StatusMessage = message;
                }
            });

            if (ok && CurrentSong != null)
            {
                await PlayQueueCurrentSongAsync(seekToSeconds: handoffPosition);
            }
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                CastStatusMessage = $"Chyba párování: {ex.Message}";
            });
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() => IsCastScanning = false);
        }
    }

    [RelayCommand]
    public async Task ConnectManualCastIpAsync()
    {
        string raw = (ManualCastIp ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        string ip = raw;
        int port = 8009;
        if (raw.Contains(':'))
        {
            var parts = raw.Split(':');
            ip = parts[0].Trim();
            if (parts.Length > 1 && int.TryParse(parts[1].Trim(), out int parsedPort) && parsedPort > 0)
            {
                port = parsedPort;
            }
        }

        if (!IPAddress.TryParse(ip, out _))
        {
            CastStatusMessage = "Zadejte platnou IPv4 adresu (např. 192.168.1.50).";
            return;
        }

        var manualDevice = new CastDeviceModel
        {
            Id = $"manual-{ip}:{port}",
            FriendlyName = $"Cast ({ip})",
            ModelName = "Ruční připojení",
            IpAddress = ip,
            Port = port,
            HasVideoOut = GetSelectedCastMode() != CastTransportMode.DefaultAudioReceiver,
            HasAudioOut = true,
            IsManual = true
        };

        if (!CastDevices.Any(d => d.IpAddress == ip))
        {
            CastDevices.Add(manualDevice);
            HasCastDevices = true;
        }

        await ConnectCastDeviceAsync(manualDevice);
    }

    [RelayCommand]
    public async Task ConnectCastDeviceAsync(CastDeviceModel? device)
    {
        if (device == null) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsCastScanning = true;
            CastStatusMessage = $"Připojuji se k {device.FriendlyName}...";
            StatusMessage = $"Připojuji Google Cast: {device.FriendlyName}...";
        });

        try
        {
            double handoffPosition = PositionSeconds;
            bool wasPlayingLocally = IsPlaying && CurrentSong != null;
            if (wasPlayingLocally)
            {
                _audioService.Pause();
            }

            bool ok = await _castService.ConnectAsync(device, GetSelectedCastMode());
            if (!ok)
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    CastStatusMessage = $"Nepodařilo se připojit k {device.FriendlyName} ({device.IpAddress}:{device.Port}).";
                    StatusMessage = CastStatusMessage;
                });
                return;
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                IsCasting = true;
                ConnectedCastDeviceName = device.FriendlyName;
                string modeLabel = _castService.CurrentState.ActiveTransportLabel
                    ?? (_castService.IsUsingDlna ? "DLNA Audio" : (_castService.IsUsingYouTubeMdx ? "YouTube Lounge" : "Audio Cast"));
                CastStatusMessage = $"Připojeno k {device.FriendlyName} ({modeLabel})";
                StatusMessage = $"📺 Připojeno: {device.FriendlyName} ({modeLabel})";
            });

            // Okamžitě předat aktuální skladbu (a frontu) na Cast zařízení
            if (CurrentSong != null)
            {
                await PlayQueueCurrentSongAsync(seekToSeconds: handoffPosition);
            }
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                CastStatusMessage = $"Chyba připojení ke Cast: {ex.Message}";
                StatusMessage = CastStatusMessage;
            });
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() => IsCastScanning = false);
        }
    }

    [RelayCommand]
    public async Task DisconnectCastAsync()
    {
        double resumeAt = PositionSeconds;
        bool wasPlaying = IsPlaying;
        await _castService.DisconnectAsync();

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsCasting = false;
            ConnectedCastDeviceName = null;
            CastStatusMessage = "Odpojeno od Google Cast.";
            StatusMessage = "Google Cast odpojeno – přehrávání zpět na PC.";
        });

        if (wasPlaying && CurrentSong != null)
        {
            await PlayQueueCurrentSongAsync(seekToSeconds: resumeAt);
        }
    }

    private void OnCastPlaybackStateUpdated(CastPlaybackState state)
    {
        if (!state.IsConnected) return;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (!IsCasting) return;
            IsPlaying = state.IsPlaying;
            if (state.CurrentTimeSeconds >= 0)
            {
                PositionSeconds = state.CurrentTimeSeconds;
                PositionText = TimeSpan.FromSeconds(state.CurrentTimeSeconds).ToString(@"m\:ss");
            }
            if (state.DurationSeconds > 0)
            {
                DurationSeconds = state.DurationSeconds;
                DurationText = TimeSpan.FromSeconds(state.DurationSeconds).ToString(@"m\:ss");
            }
            _telemetryService.OnPositionTick(PositionSeconds, DurationSeconds, IsPlaying);
            _recapStatsService.OnPlaybackTick(IsPlaying);
            _audioService.UpdateMediaPlaybackStatus(IsPlaying);
        });
    }

    [RelayCommand]
    public async Task RefreshLoungePairingCodeAsync()
    {
        LoungeStatusText = "Generuji nový párovací kód TV...";
        var code = await _loungeReceiver.RefreshPairingCodeAsync();
        SyncLoungeStateToUi();
        if (!string.IsNullOrWhiteSpace(code))
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = $"Nový párovací kód TV: {code}";
            });
        }
    }

    private void SyncLoungeStateToUi()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            LoungePairingCode = _loungeReceiver.PairingCode;
            LoungeStatusText = _loungeReceiver.StatusText;
        });
    }

    private async Task<bool> ConfirmDialPairingOnUiAsync(string remoteIp, string appDisplayName)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            try
            {
                var mainWin = App.MainWindow;
                var xamlRoot = mainWin?.Content?.XamlRoot;
                if (mainWin == null || xamlRoot == null || !mainWin.AppWindow.IsVisible)
                {
                    StatusMessage = $"Blokován pokus o připojení z {remoteIp} (okno Melodia není zobrazeno).";
                    tcs.TrySetResult(false);
                    return;
                }

                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = "Žádost o připojení z telefonu",
                    Content = $"Zařízení v místní síti ({remoteIp}) se chce připojit k Melodiu přes {appDisplayName} a ovládat přehrávání.\n\nChcete toto zařízení povolit?",
                    PrimaryButtonText = "Povolit",
                    CloseButtonText = "Odmítnout",
                    DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
                    XamlRoot = xamlRoot
                };

                var result = await dialog.ShowAsync();
                tcs.TrySetResult(result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary);
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        });

        return await tcs.Task;
    }

    private async Task HandleLoungeRemoteCommandAsync(LoungeRemoteCommand cmd)
    {
        try
        {
            switch (cmd.Type)
            {
                case LoungeCommandType.SetPlaylist:
                case LoungeCommandType.UpdatePlaylist:
                    {
                        var ids = cmd.VideoIds.Where(SecurityValidators.IsValidVideoId).ToList();
                        if (ids.Count == 0 && SecurityValidators.IsValidVideoId(cmd.VideoId))
                        {
                            ids.Add(cmd.VideoId!);
                        }
                        if (ids.Count == 0) return;

                        string targetId = SecurityValidators.IsValidVideoId(cmd.VideoId)
                            ? cmd.VideoId!
                            : ids[Math.Clamp(cmd.CurrentIndex, 0, ids.Count - 1)];

                        _loungeEnrichCts?.Cancel();
                        _loungeEnrichCts = new System.Threading.CancellationTokenSource();
                        var enrichCt = _loungeEnrichCts.Token;

                        bool shouldSwitchTrack = cmd.Type == LoungeCommandType.SetPlaylist;

                        // VŠE (úprava fronty i spuštění přehrávání) spustíme OKAMŽITĚ na UI vlákně bez čekání na síťová metadata
                        var queueSongs = new List<SongModel>();
                        SongModel? targetSongRef = null;
                        int startIdx = 0;

                        await MainThread.InvokeOnMainThreadAsync(() =>
                        {
                            var existingById = PlaybackQueue
                                .Where(s => !string.IsNullOrWhiteSpace(s.VideoId))
                                .GroupBy(s => s.VideoId)
                                .ToDictionary(g => g.Key, g => g.First());

                            foreach (var id in ids.Take(40))
                            {
                                if (existingById.TryGetValue(id, out var known))
                                {
                                    queueSongs.Add(known);
                                }
                                else
                                {
                                    queueSongs.Add(new SongModel
                                    {
                                        VideoId = id,
                                        Title = "Načítám skladbu...",
                                        Artist = "YouTube Music",
                                        ThumbnailUrl = $"https://i.ytimg.com/vi/{id}/hqdefault.jpg"
                                    });
                                }
                            }

                            startIdx = queueSongs.FindIndex(s => s.VideoId == targetId);
                            if (startIdx < 0) startIdx = 0;
                            targetSongRef = queueSongs[startIdx];

                            bool isSameActiveSong = CurrentSong != null &&
                                string.Equals(CurrentSong.VideoId, targetId, StringComparison.Ordinal);

                            PlaybackQueue.Clear();
                            _originalQueue.Clear();
                            foreach (var s in queueSongs)
                            {
                                PlaybackQueue.Add(s);
                                _originalQueue.Add(s);
                            }
                            CurrentQueueIndex = startIdx;
                            IsShuffle = false;

                            if (shouldSwitchTrack || !isSameActiveSong)
                            {
                                StatusMessage = $"📱 Přepínám z telefonu: {targetSongRef.Title}";
                                _ = PlayQueueCurrentSongAsync(seekToSeconds: cmd.SeekSeconds);
                            }
                            else
                            {
                                _loungeReceiver.UpdateLocalState(CurrentSong, IsPlaying, PositionSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true, listId: cmd.PlaylistId, currentIndex: startIdx);
                            }
                        });

                        // Paralelně na pozadí doplnit reálný název a interpreta cílové skladby i ostatních položek ve frontě
                        _ = Task.Run(async () =>
                        {
                            // 1. Nejprve bleskově aktualizovat hlavní přehrávanou skladbu
                            if (targetSongRef != null && (targetSongRef.Title == "Načítám skladbu..." || targetSongRef.Title.StartsWith("Skladba (", StringComparison.Ordinal)))
                            {
                                try
                                {
                                    var primaryMeta = await _ytService.GetSongMetadataAsync(targetId);
                                    if (!enrichCt.IsCancellationRequested)
                                    {
                                        MainThread.BeginInvokeOnMainThread(() =>
                                        {
                                            targetSongRef.Title = primaryMeta.Title;
                                            targetSongRef.Artist = primaryMeta.Artist;
                                            targetSongRef.Duration = primaryMeta.Duration;
                                            if (!string.IsNullOrWhiteSpace(primaryMeta.ThumbnailUrl))
                                                targetSongRef.ThumbnailUrl = primaryMeta.ThumbnailUrl;

                                            if (CurrentSong != null && CurrentSong.VideoId == targetId)
                                            {
                                                CurrentSong = primaryMeta;
                                                int idx = PlaybackQueue.IndexOf(targetSongRef);
                                                if (idx >= 0) PlaybackQueue[idx] = primaryMeta;
                                                _audioService.UpdateMediaMetadata(primaryMeta.Title, primaryMeta.Artist, primaryMeta.ThumbnailUrl, canPrevious: true, canNext: true);
                                                StatusMessage = $"▶ {primaryMeta.Title}";
                                            }
                                        });
                                    }
                                }
                                catch { }
                            }

                            // 2. Paralelně doplnit názvy pro následujících 12 skladeb ve frontě (max 4 souběžně)
                            using var sem = new System.Threading.SemaphoreSlim(4, 4);
                            var enrichTasks = queueSongs
                                .Where(s => s.VideoId != targetId && (s.Title == "Načítám skladbu..." || s.Title.StartsWith("Skladba (", StringComparison.Ordinal)))
                                .Take(12)
                                .Select(async qSong =>
                                {
                                    await sem.WaitAsync(enrichCt);
                                    try
                                    {
                                        if (enrichCt.IsCancellationRequested) return;
                                        var meta = await _ytService.GetSongMetadataAsync(qSong.VideoId);
                                        if (enrichCt.IsCancellationRequested) return;
                                        MainThread.BeginInvokeOnMainThread(() =>
                                        {
                                            int idx = PlaybackQueue.IndexOf(qSong);
                                            if (idx >= 0)
                                            {
                                                PlaybackQueue[idx] = meta;
                                            }
                                        });
                                    }
                                    catch { }
                                    finally
                                    {
                                        sem.Release();
                                    }
                                });
                            try { await Task.WhenAll(enrichTasks); } catch { }
                        }, enrichCt);
                    }
                    break;

                case LoungeCommandType.Play:
                    MainThread.BeginInvokeOnMainThread(() => { if (!IsPlaying && CurrentSong != null) _ = PlayPauseAsync(); });
                    break;

                case LoungeCommandType.Pause:
                    MainThread.BeginInvokeOnMainThread(() => { if (IsPlaying) _ = PlayPauseAsync(); });
                    break;

                case LoungeCommandType.Stop:
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        if (IsCasting) _ = DisconnectCastAsync();
                        else _audioService.Stop();
                        IsPlaying = false;
                    });
                    break;

                case LoungeCommandType.Next:
                    MainThread.BeginInvokeOnMainThread(() => _ = PlayNextSongAsync());
                    break;

                case LoungeCommandType.Previous:
                    MainThread.BeginInvokeOnMainThread(() => _ = PlayPreviousSongAsync());
                    break;

                case LoungeCommandType.SeekTo:
                    MainThread.BeginInvokeOnMainThread(() => SeekTo(TimeSpan.FromSeconds(cmd.SeekSeconds)));
                    break;

                case LoungeCommandType.SetVolume:
                    MainThread.BeginInvokeOnMainThread(() => Volume = Math.Clamp(cmd.VolumePercent / 100.0, 0.0, 1.0));
                    break;

                case LoungeCommandType.AddVideo:
                    if (SecurityValidators.IsValidVideoId(cmd.VideoId))
                    {
                        var added = await _ytService.GetSongMetadataAsync(cmd.VideoId!);
                        MainThread.BeginInvokeOnMainThread(() => AddToQueue(added));
                    }
                    break;

                case LoungeCommandType.RemoveVideo:
                    if (SecurityValidators.IsValidVideoId(cmd.VideoId))
                    {
                        MainThread.BeginInvokeOnMainThread(() =>
                        {
                            var found = PlaybackQueue.FirstOrDefault(s => s.VideoId == cmd.VideoId);
                            if (found != null) RemoveFromQueue(found);
                        });
                    }
                    break;

                case LoungeCommandType.ClearPlaylist:
                    MainThread.BeginInvokeOnMainThread(ClearQueue);
                    break;

                case LoungeCommandType.GetNowPlaying:
                    _loungeReceiver.UpdateLocalState(CurrentSong, IsPlaying, PositionSeconds, DurationSeconds, (int)(Volume * 100), pushImmediately: true);
                    break;
            }
        }
        catch (Exception ex)
        {
            VmLog($"[LoungeReceiver Cmd] Chyba: {ex.Message}");
        }
    }

    #endregion

    [RelayCommand]
    private void ToggleShuffle()
    {
        IsShuffle = !IsShuffle;
        if (IsShuffle)
        {
            ApplyShuffle();
        }
        else
        {
            RemoveShuffle();
        }
        _audioService.UpdateMediaModes(IsShuffle, RepeatMode);
    }

    [RelayCommand]
    private void ToggleRepeat()
    {
        RepeatMode = (RepeatMode + 1) % 3;
        _audioService.UpdateMediaModes(IsShuffle, RepeatMode);
    }

    [RelayCommand]
    public async Task PlayFromQueueAsync(SongModel? song)
    {
        if (song == null) return;
        int index = PlaybackQueue.IndexOf(song);
        if (index >= 0)
        {
            CurrentQueueIndex = index;
            await PlayQueueCurrentSongAsync();
        }
    }

    [RelayCommand]
    private void ClearQueue()
    {
        PlaybackQueue.Clear();
        _originalQueue.Clear();
        CurrentQueueIndex = -1;
        CurrentSong = null;
        SelectedQueueSong = null;
        _audioService.Stop();
        IsPlaying = false;
        StatusMessage = "Fronta byla vymazána.";
    }

    [RelayCommand]
    private void RemoveFromQueue(SongModel? song)
    {
        if (song == null) return;
        
        int index = PlaybackQueue.IndexOf(song);
        if (index >= 0)
        {
            PlaybackQueue.RemoveAt(index);
            
            var origIndex = _originalQueue.IndexOf(song);
            if (origIndex >= 0)
                _originalQueue.RemoveAt(origIndex);

            if (index < CurrentQueueIndex)
            {
                CurrentQueueIndex--;
            }
            else if (index == CurrentQueueIndex)
            {
                if (PlaybackQueue.Count > 0)
                {
                    if (CurrentQueueIndex >= PlaybackQueue.Count)
                    {
                        CurrentQueueIndex = 0;
                    }
                    _ = PlayQueueCurrentSongAsync();
                }
                else
                {
                    ClearQueue();
                }
            }
        }
    }

    private void ApplyShuffle()
    {
        if (PlaybackQueue.Count <= 1) return;

        var current = CurrentSong;
        var otherSongs = PlaybackQueue.Where(s => s != current).ToList();

        var rng = new Random();
        int n = otherSongs.Count;
        while (n > 1)
        {
            n--;
            int k = rng.Next(n + 1);
            var value = otherSongs[k];
            otherSongs[k] = otherSongs[n];
            otherSongs[n] = value;
        }

        PlaybackQueue.Clear();
        if (current != null)
        {
            PlaybackQueue.Add(current);
        }
        foreach (var s in otherSongs)
        {
            PlaybackQueue.Add(s);
        }
        CurrentQueueIndex = current != null ? 0 : -1;
    }

    private void RemoveShuffle()
    {
        if (_originalQueue.Count == 0) return;

        var current = CurrentSong;
        PlaybackQueue.Clear();
        foreach (var s in _originalQueue)
        {
            PlaybackQueue.Add(s);
        }

        if (current != null)
        {
            CurrentQueueIndex = PlaybackQueue.IndexOf(current);
        }
    }

    private void PersistUpdatedCookies(List<Cookie> cookies)
    {
        if (cookies == null || cookies.Count == 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var dtos = cookies.Select(c => new CookieDto
                {
                    Name = c.Name,
                    Value = c.Value,
                    Domain = c.Domain,
                    Path = c.Path
                }).ToList();
                var json = System.Text.Json.JsonSerializer.Serialize(dtos);
                await SecureStorage.Default.SetAsync("ytm_cookies", json);
            }
            catch { }
        });
    }

    public async Task<bool> TrySilentRefreshSessionAsync(bool force = false)
    {
        try
        {
            var refresh = await _webViewAuthService.RefreshCookiesAsync(navigateToRefresh: true, force: force);
            if (refresh != null && WebViewAuthService.HasValidAuthCookies(refresh.Cookies))
            {
                if (!string.IsNullOrWhiteSpace(refresh.ClientVersion))
                {
                    _ytService.SetClientVersion(refresh.ClientVersion);
                    Preferences.Default.Set("ytm_client_version", refresh.ClientVersion);
                }

                PersistUpdatedCookies(refresh.Cookies);
                _ytService.InitializeClient(refresh.Cookies);
                _lastSessionCheckUtc = DateTime.UtcNow;

                MainThread.BeginInvokeOnMainThread(() =>
                {
                    IsLoggedIn = true;
                    UserProfile.LastSyncedAt = DateTime.Now;
                    UserProfile.SessionStatusText = "Přihlášení aktivní • Automaticky obnoveno";
                });
                VmLog("[Auth] Tichá obnova cookies z WebView2 úspěšná.");
                return true;
            }
        }
        catch (Exception ex)
        {
            VmLog($"[Auth] Tichá obnova cookies selhala: {ex.Message}");
        }
        return false;
    }

    [RelayCommand]
    public async Task RefreshSessionManuallyAsync()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsProfileLoading = true;
            StatusMessage = "Obnovuji přihlášení k YouTube Music...";
        });

        try
        {
            bool ok = await TrySilentRefreshSessionAsync(force: true);
            await LoadUserProfileAsync();
            if (ok)
            {
                _ = Task.Run(LoadLibraryAsync);
                _ = Task.Run(LoadHomeRecommendationsAsync);
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    StatusMessage = "Přihlášení bylo úspěšně obnoveno.";
                });
            }
            else
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    StatusMessage = "Obnova cookies neuspěla – případně se přihlaste znovu.";
                });
            }
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() => IsProfileLoading = false);
        }
    }

    public async Task OnWindowResumedAsync()
    {
        if (!IsLoggedIn) return;
        if ((DateTime.UtcNow - _lastSessionCheckUtc) < TimeSpan.FromMinutes(10)) return;

        _lastSessionCheckUtc = DateTime.UtcNow;
        await Task.Run(async () =>
        {
            try
            {
                var profile = await _ytService.GetAccountProfileFullAsync();
                if (profile != null && !string.IsNullOrWhiteSpace(profile.Name))
                {
                    ApplyAccountProfileToUi(profile);
                }
                else
                {
                    bool refreshed = await TrySilentRefreshSessionAsync(force: false);
                    if (refreshed)
                    {
                        var retryProfile = await _ytService.GetAccountProfileFullAsync();
                        if (retryProfile != null) ApplyAccountProfileToUi(retryProfile);
                    }
                }
                await CheckCrossDeviceResumeAsync();
            }
            catch { }
        });
    }

    private void ApplyAccountProfileToUi(AccountProfileResult profile)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (!string.IsNullOrWhiteSpace(profile.Name))
            {
                UserProfileName = profile.Name;
                UserProfile.Name = profile.Name;
            }
            if (!string.IsNullOrWhiteSpace(profile.AvatarUrl))
            {
                UserAvatarUrl = profile.AvatarUrl;
                UserProfile.AvatarUrl = profile.AvatarUrl;
            }
            if (!string.IsNullOrWhiteSpace(profile.Handle))
            {
                UserProfile.Handle = profile.Handle;
            }
            if (!string.IsNullOrWhiteSpace(profile.Email))
            {
                UserProfile.Email = profile.Email;
            }
            if (!string.IsNullOrWhiteSpace(profile.ChannelId))
            {
                UserProfile.ChannelId = profile.ChannelId;
            }
            if (!string.IsNullOrWhiteSpace(profile.RecapBrowseId))
            {
                UserProfile.RecapBrowseId = profile.RecapBrowseId;
            }
            UserProfile.LastSyncedAt = DateTime.Now;
            UserProfile.SessionStatusText = "Přihlášení aktivní • Trvalá relace";
        });
    }

    private void UpdateGoogleTelemetryStatusText()
    {
        if (!IsGoogleTelemetryEnabled)
        {
            GoogleTelemetryStatusText = "Google Recap & Historie: Pozastaveno";
            return;
        }

        int pings = _telemetryService?.SuccessfulPingsCount ?? 0;
        GoogleTelemetryStatusText = pings > 0
            ? $"Google Recap & Historie: Aktivní • {pings} synchronizací"
            : "Google Recap & Historie: Aktivní (počítá minuty)";
    }

    [RelayCommand]
    public void SelectRecapPeriod(string period)
    {
        if (string.IsNullOrWhiteSpace(period)) return;
        SelectedRecapPeriod = period;
        RefreshLocalRecap();
    }

    public void RefreshLocalRecap()
    {
        try
        {
            var period = SelectedRecapPeriod switch
            {
                "Week" => RecapPeriod.Week,
                "Year" => RecapPeriod.Year,
                "AllTime" => RecapPeriod.AllTime,
                _ => RecapPeriod.Month
            };

            var summary = _recapStatsService.ComputeSummary(period);

            void Apply()
            {
                LocalRecap = summary;
                HasLocalRecapData = summary.HasData;

                RecapTopArtists.Clear();
                foreach (var a in summary.TopArtists) RecapTopArtists.Add(a);
                HasRecapTopArtists = RecapTopArtists.Count > 0;

                RecapTopSongs.Clear();
                foreach (var s in summary.TopSongs) RecapTopSongs.Add(s);
                HasRecapTopSongs = RecapTopSongs.Count > 0;
            }

            if (MainThread.IsMainThread) Apply();
            else MainThread.BeginInvokeOnMainThread(Apply);
        }
        catch { }
    }

    public async Task LoadUserProfileAsync()
    {
        RefreshLocalRecap();
        UpdateGoogleTelemetryStatusText();
        if (!IsLoggedIn) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsProfileLoading = true;
            StatusMessage = "Načítám profil uživatele...";
        });

        try
        {
            await _ytService.EnsureInitializedAsync();

            var profile = await _ytService.GetAccountProfileFullAsync();
            if (profile != null)
            {
                ApplyAccountProfileToUi(profile);
            }

            var historyTask = _ytService.GetAccountHistoryAsync(60);
            var youtubeHistoryTask = _ytService.GetYouTubeWatchHistoryAsync(60);
            var libraryPlaylistsTask = LibraryPlaylists.Count > 0
                ? Task.FromResult(LibraryPlaylists.ToList())
                : _ytService.GetLibraryPlaylistsAsync();
            var channelPlaylistsTask = !string.IsNullOrWhiteSpace(profile?.ChannelId)
                ? _ytService.GetUserChannelPlaylistsAsync(profile!.ChannelId!)
                : Task.FromResult(new List<PlaylistModel>());
            var recapTask = _ytService.GetRecapPlaylistsAsync(profile?.RecapBrowseId);

            await Task.WhenAll(historyTask, youtubeHistoryTask, libraryPlaylistsTask, channelPlaylistsTask, recapTask);

            var history = await historyTask;
            var ytHistory = await youtubeHistoryTask;
            var libPlaylists = await libraryPlaylistsTask;
            var chPlaylists = await channelPlaylistsTask;
            var recapPlaylists = await recapTask;

            _cachedYtmHistory = history;
            _cachedYoutubeHistory = ytHistory;

            // Sloučit vlastní playlisty (kanál + upravitelné z knihovny)
            var mergedUserPlaylists = new List<PlaylistModel>();
            var seenPl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in chPlaylists.Concat(libPlaylists.Where(x => x.CanEdit || _ytService.IsUserCreator(x.Creator))))
            {
                if (!string.IsNullOrEmpty(p.Id) && seenPl.Add(p.Id))
                {
                    mergedUserPlaylists.Add(p);
                }
            }
            if (mergedUserPlaylists.Count == 0)
            {
                mergedUserPlaylists.AddRange(libPlaylists.Take(12));
            }

            // Sloučit Google Recap playlisty (z Recap browseId + z knihovny obsahující "Recap" / "Přehled")
            var mergedRecaps = new List<PlaylistModel>();
            var seenRecap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in recapPlaylists.Concat(libPlaylists.Where(p =>
                p.Title.Contains("Recap", StringComparison.OrdinalIgnoreCase) ||
                p.Title.Contains("Přehled", StringComparison.OrdinalIgnoreCase))))
            {
                if (!string.IsNullOrEmpty(r.Id) && seenRecap.Add(r.Id))
                {
                    mergedRecaps.Add(r);
                }
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (SelectedProfileHistorySource == "YouTubeMusic" && history.Count == 0 && ytHistory.Count > 0)
                {
                    SelectedProfileHistorySource = "YouTube";
                }
                ApplySelectedProfileHistoryToUi();

                UserProfile.UserPlaylists.Clear();
                foreach (var up in mergedUserPlaylists) UserProfile.UserPlaylists.Add(up);
                HasProfilePlaylists = UserProfile.UserPlaylists.Count > 0;

                UserProfile.RecapPlaylists.Clear();
                foreach (var rp in mergedRecaps) UserProfile.RecapPlaylists.Add(rp);
                HasProfileRecapPlaylists = UserProfile.RecapPlaylists.Count > 0;

                StatusMessage = $"Profil načten ({UserProfile.Name})";
            });
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = $"Chyba při načítání profilu: {ex.Message}";
            });
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() => IsProfileLoading = false);
        }
    }

    private void ApplySelectedProfileHistoryToUi()
    {
        List<SongModel> items = SelectedProfileHistorySource switch
        {
            "YouTube" => _cachedYoutubeHistory ?? new List<SongModel>(),
            "Local" => _recapStatsService.GetRecentHistory(60),
            _ => _cachedYtmHistory ?? new List<SongModel>()
        };

        UserProfile.RecentHistory.Clear();
        foreach (var h in items.Take(60))
        {
            UserProfile.RecentHistory.Add(h);
        }

        HasProfileHistory = UserProfile.RecentHistory.Count > 0;

        ProfileHistorySubtitle = SelectedProfileHistorySource switch
        {
            "YouTube" => items.Count > 0
                ? $"Historie sledování z YouTube napříč všemi zařízeními • {items.Count} položek"
                : "Historie sledování z klasického YouTube (mobil, web, TV)",
            "Local" => items.Count > 0
                ? $"Lokální historie přehrávání přímo v Melodiu • {items.Count} skladeb"
                : "Lokální historie přehrávání v této aplikaci",
            _ => items.Count > 0
                ? $"YouTube Music historie ze všech zařízení (mobil, web, TV, Melodium) • {items.Count} skladeb"
                : "YouTube Music historie ze všech zařízení připojených ke stejnému účtu"
        };

        ProfileHistoryEmptyMessage = SelectedProfileHistorySource switch
        {
            "YouTube" => "Na účtu nebyla nalezena žádná YouTube historie sledování (zkontroluj, zda není na Google účtu pozastavena historie sledování).",
            "Local" => "V Melodiu zatím nemáš žádnou uloženou historii přehrávání.",
            _ => "V historii YouTube Music zatím nejsou žádné skladby. Zkus přepnout na záložku YouTube nebo zkontroluj historii sledování na Google účtu."
        };
    }

    [RelayCommand]
    public async Task SelectProfileHistorySourceAsync(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return;
        SelectedProfileHistorySource = source;

        if (source == "Local")
        {
            MainThread.BeginInvokeOnMainThread(ApplySelectedProfileHistoryToUi);
            return;
        }

        bool needsFetch = (source == "YouTubeMusic" && _cachedYtmHistory == null)
                       || (source == "YouTube" && _cachedYoutubeHistory == null);

        if (!needsFetch)
        {
            MainThread.BeginInvokeOnMainThread(ApplySelectedProfileHistoryToUi);
            return;
        }

        await RefreshProfileHistoryAsync();
    }

    [RelayCommand]
    public async Task RefreshProfileHistoryAsync()
    {
        if (SelectedProfileHistorySource == "Local")
        {
            MainThread.BeginInvokeOnMainThread(ApplySelectedProfileHistoryToUi);
            return;
        }

        if (!IsLoggedIn || IsProfileHistoryLoading) return;

        MainThread.BeginInvokeOnMainThread(() => IsProfileHistoryLoading = true);
        try
        {
            await _ytService.EnsureInitializedAsync();

            if (SelectedProfileHistorySource == "YouTube")
            {
                _cachedYoutubeHistory = await _ytService.GetYouTubeWatchHistoryAsync(60);
            }
            else
            {
                _cachedYtmHistory = await _ytService.GetAccountHistoryAsync(60);
            }

            MainThread.BeginInvokeOnMainThread(ApplySelectedProfileHistoryToUi);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RefreshProfileHistoryAsync] Chyba: {ex.Message}");
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() => IsProfileHistoryLoading = false);
        }
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        _audioService.Stop();

        SecureStorage.Default.Remove("ytm_cookies");
        Preferences.Default.Set<string?>("ytm_client_version", null);
        _ytService.InitializeClient(null);

        // Smazat cookies i v trvalém WebView2 profilu, aby přepnutí účtu nezapamatovalo starý účet
        try { await _webViewAuthService.ClearWebViewCookiesAsync(); } catch { }

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsLoggedIn = false;
            UserProfileName = "Nepřihlášen";
            UserAvatarUrl = null;
            UserProfile = new UserProfileModel();
            _cachedYtmHistory = null;
            _cachedYoutubeHistory = null;
            SelectedProfileHistorySource = "YouTubeMusic";
            HasProfileHistory = false;
            HasProfilePlaylists = false;
            HasProfileRecapPlaylists = false;
            LibrarySongs.Clear();
            LibraryPlaylists.Clear();
            EditablePlaylists.Clear();
            CurrentPlaylist = null;
            CurrentPlaylistSongs.Clear();
            LibraryAlbums.Clear();
            LibraryArtists.Clear();
            PlaybackQueue.Clear();
            CurrentSong = null;
            IsPlaying = false;

            StatusMessage = "Uživatel byl odhlášen.";
            ClearNavigationHistory();
            CurrentView = "Home";
        });
    }

    public async Task LoadSavedSessionAsync()
    {
        try
        {
            List<Cookie>? cookies = null;

            var json = await SecureStorage.Default.GetAsync("ytm_cookies");
            if (!string.IsNullOrEmpty(json))
            {
                var dtos = System.Text.Json.JsonSerializer.Deserialize<List<CookieDto>>(json);
                if (dtos != null && dtos.Count > 0)
                {
                    cookies = dtos.Select(d => new Cookie(d.Name, d.Value, string.IsNullOrEmpty(d.Path) ? "/" : d.Path, string.IsNullOrEmpty(d.Domain) ? ".youtube.com" : d.Domain)).ToList();
                }
            }

            // Pokud settings.json cookies neobsahuje, zkusíme tiše přečíst trvalý WebView2 profil
            if (!WebViewAuthService.HasValidAuthCookies(cookies))
            {
                await Task.Delay(500); // Počkat na připojení AuthWebViewHost v MainView.Loaded
                var wvResult = await _webViewAuthService.RefreshCookiesAsync(navigateToRefresh: false);
                if (wvResult != null && WebViewAuthService.HasValidAuthCookies(wvResult.Cookies))
                {
                    cookies = wvResult.Cookies;
                    PersistUpdatedCookies(cookies);
                }
            }

            if (WebViewAuthService.HasValidAuthCookies(cookies))
            {
                _ytService.InitializeClient(cookies);
                _lastSessionCheckUtc = DateTime.UtcNow;

                MainThread.BeginInvokeOnMainThread(() =>
                {
                    IsLoggedIn = true;
                    if (string.IsNullOrWhiteSpace(UserProfileName) || UserProfileName == "Nepřihlášen")
                    {
                        UserProfileName = "Můj účet";
                    }
                    StatusMessage = "Relace obnovena.";
                });

                // OKAMŽITĚ načíst domovskou obrazovku, knihovnu i continuity bez blokování na WebView2 obnovu
                _ = Task.Run(LoadHomeRecommendationsAsync);
                _ = Task.Run(LoadLibraryAsync);
                _ = Task.Run(CheckCrossDeviceResumeAsync);

                // Zahřát YoutubeExplode resolver na pozadí (pokud obnovená skladba ještě není v cache)
                if (CurrentSong != null && !string.IsNullOrWhiteSpace(CurrentSong.VideoId) && !_audioService.TryGetCachedAudio(CurrentSong.VideoId, out _))
                {
                    var warmId = CurrentSong.VideoId;
                    var warmQuery = $"{CurrentSong.Title} {CurrentSong.Artist}";
                    _ = Task.Run(async () =>
                    {
                        try { await _ytService.GetAudioStreamUrlAsync(warmId, warmQuery); } catch { }
                    });
                }

                // Ověření živé relace a případnou tichou obnovu cookies provést neblokujícím způsobem na pozadí
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var profile = await _ytService.GetAccountProfileFullAsync();
                        if (profile != null && !string.IsNullOrWhiteSpace(profile.Name))
                        {
                            ApplyAccountProfileToUi(profile);
                        }
                        else
                        {
                            VmLog("[Auth] Uložené cookies nevrátily profil – spouštím tichou obnovu přes WebView2 na pozadí...");
                            await Task.Delay(300);
                            bool refreshed = await TrySilentRefreshSessionAsync(force: true);
                            if (refreshed)
                            {
                                var retryProfile = await _ytService.GetAccountProfileFullAsync();
                                if (retryProfile != null) ApplyAccountProfileToUi(retryProfile);
                                _ = Task.Run(LoadHomeRecommendationsAsync);
                                _ = Task.Run(LoadLibraryAsync);
                            }
                        }
                    }
                    catch { }
                });
                return;
            }
        }
        catch (Exception ex)
        {
            VmLog($"[Auth] Chyba při načítání relace: {ex.Message}");
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = $"Nepodařilo se načíst relaci: {ex.Message}";
            });
        }

        // Pokud není přihlášen, načteme alespoň domovskou obrazovku
        _ = Task.Run(LoadHomeRecommendationsAsync);
    }

    public async Task SaveSessionAsync(List<Cookie> cookies, string? clientVersion = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(clientVersion))
            {
                _ytService.SetClientVersion(clientVersion);
                Preferences.Default.Set("ytm_client_version", clientVersion);
            }

            var dtos = cookies.Select(c => new CookieDto { Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path }).ToList();
            var json = System.Text.Json.JsonSerializer.Serialize(dtos);
            await SecureStorage.Default.SetAsync("ytm_cookies", json);

            _ytService.InitializeClient(cookies);
            _lastSessionCheckUtc = DateTime.UtcNow;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                IsLoggedIn = true;
                UserProfileName = "Můj účet";
                StatusMessage = "Přihlášení uloženo!";
            });

            _ = Task.Run(async () =>
            {
                var profile = await _ytService.GetAccountProfileFullAsync();
                if (profile != null) ApplyAccountProfileToUi(profile);
            });
            _ = Task.Run(LoadHomeRecommendationsAsync);
            _ = Task.Run(LoadLibraryAsync);
            _ = Task.Run(CheckCrossDeviceResumeAsync);
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = $"Chyba při ukládání přihlášení: {ex.Message}";
            });
        }
    }

    public void SavePlaybackSession()
    {
        try
        {
            if (CurrentSong == null && PlaybackQueue.Count == 0) return;

            var session = new PlaybackSessionModel
            {
                CurrentSong = CurrentSong,
                PositionSeconds = 0, // Uchovává se pouze poslední skladba, nikoli pozice ve skladbě
                DurationSeconds = DurationSeconds,
                Queue = PlaybackQueue.ToList(),
                QueueIndex = CurrentQueueIndex,
                SavedAt = DateTime.UtcNow
            };

            var json = JsonSerializer.Serialize(session);
            Preferences.Default.Set("LastPlaybackSession", json);
            VmLog($"[Session] Uložena relace: {session.CurrentSong?.Title} ({session.Queue.Count} skladeb ve frontě, začátek skladby 0:00)");
        }
        catch (Exception ex)
        {
            VmLog($"[Session] Chyba při ukládání relace: {ex.Message}");
        }
    }

    public void RestorePlaybackSession()
    {
        try
        {
            var json = Preferences.Default.Get<string?>("LastPlaybackSession", null);
            if (string.IsNullOrWhiteSpace(json)) return;

            var session = JsonSerializer.Deserialize<PlaybackSessionModel>(json);
            if (session == null || (session.CurrentSong == null && (session.Queue == null || session.Queue.Count == 0))) return;

            if (MainThread.IsMainThread)
            {
                ApplyRestoredSession(session);
            }
            else
            {
                MainThread.BeginInvokeOnMainThread(() => ApplyRestoredSession(session));
            }
        }
        catch (Exception ex)
        {
            VmLog($"[Session] Chyba při obnovení relace: {ex.Message}");
        }
    }

    private void ApplyRestoredSession(PlaybackSessionModel session)
    {
        _isRestoringSession = true;
        try
        {
            PlaybackQueue.Clear();
            _originalQueue.Clear();
            if (session.Queue != null)
            {
                foreach (var s in session.Queue)
                {
                    PlaybackQueue.Add(s);
                    _originalQueue.Add(s);
                }
            }

            CurrentQueueIndex = session.QueueIndex >= 0 && session.QueueIndex < PlaybackQueue.Count
                ? session.QueueIndex
                : (PlaybackQueue.Count > 0 ? 0 : -1);

            CurrentSong = session.CurrentSong;
            SelectedQueueSong = session.CurrentSong;
            if (session.CurrentSong != null)
            {
                IsCurrentSongLiked = session.CurrentSong.IsLiked;
            }

            // Uchovává se pouze poslední skladba a nikoli kde v té skladbě uživatel skončil (vždy začátek 0:00)
            PositionSeconds = 0;
            DurationSeconds = session.DurationSeconds > 0
                ? session.DurationSeconds
                : DiscordRpcService.ParseDurationToSeconds(session.CurrentSong?.Duration);

            PositionText = "0:00";
            DurationText = DurationSeconds > 0 ? TimeSpan.FromSeconds(DurationSeconds).ToString(@"m\:ss") : "0:00";

            _isRestoredSessionPending = true;
            _restoredPositionSeconds = 0;
            StatusMessage = $"Předchozí relace načtena: {session.CurrentSong?.Title}";
            VmLog($"[Session] Obnovena relace přehrávače: {session.CurrentSong?.Title} (od začátku 0:00)");

            // Okamžitě synchronizovat načtenou skladbu i její pozici (0:00) a délku do Discord RPC
            _discordRpcService?.UpdatePlaybackState(session.CurrentSong, IsPlaying, 0, DurationSeconds);
        }
        finally
        {
            _isRestoringSession = false;
        }
    }

    public async Task CheckCrossDeviceResumeAsync()
    {
        await CheckCrossDeviceResumeAsync(ignoreDismissed: false);
    }

    public async Task CheckCrossDeviceResumeAsync(bool ignoreDismissed)
    {
        try
        {
            if (!IsLoggedIn) return;

            var history = await _ytService.GetAccountHistoryAsync();
            if (history == null || history.Count == 0) return;

            var latest = history[0];
            if (latest == null || string.IsNullOrWhiteSpace(latest.VideoId)) return;

            // Pokud aktuálně přehrávaná skladba nebo naposledy hlášená z Melodia je přesně tato, nenabízet
            if (CurrentSong != null && CurrentSong.VideoId == latest.VideoId) return;
            if (!ignoreDismissed && !string.IsNullOrEmpty(_lastMelodiumReportedVideoId) && _lastMelodiumReportedVideoId == latest.VideoId) return;
            if (!ignoreDismissed && !string.IsNullOrEmpty(_dismissedCrossDeviceVideoId) && _dismissedCrossDeviceVideoId == latest.VideoId) return;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                CrossDeviceResumeSong = latest;
                CrossDeviceResumeDescription = $"{latest.Title} • {latest.Artist}";
                HasCrossDeviceResumeSong = true;
                VmLog($"[CrossDeviceResume] Nalezena skladba z jiného zařízení: {latest.Title}");
            });
        }
        catch (Exception ex)
        {
            VmLog($"[CrossDeviceResume] Chyba: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task CheckCrossDeviceManuallyAsync()
    {
        if (!IsLoggedIn) return;
        MainThread.BeginInvokeOnMainThread(() => StatusMessage = "Kontroluji přehrávání z ostatních zařízení...");
        var prev = CrossDeviceResumeSong?.VideoId;
        await CheckCrossDeviceResumeAsync(ignoreDismissed: true);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (HasCrossDeviceResumeSong && CrossDeviceResumeSong != null)
            {
                StatusMessage = $"Nalezena skladba z jiného zařízení: {CrossDeviceResumeSong.Title}";
            }
            else
            {
                StatusMessage = "Vše je synchronizováno – na jiném zařízení nebyla zjištěna novější skladba.";
            }
        });
    }

    [RelayCommand]
    public async Task ResumeCrossDeviceSongAsync()
    {
        if (CrossDeviceResumeSong == null) return;
        var song = CrossDeviceResumeSong;
        HasCrossDeviceResumeSong = false;
        _dismissedCrossDeviceVideoId = song.VideoId;
        _isRestoredSessionPending = false;
        await PlaySongAsync(song);
        // Okamžitě dotáhnout související frontu z YouTube Music, aby poslech plynule pokračoval
        EnsureInfiniteQueue(song.VideoId);
    }

    [RelayCommand]
    public void DismissCrossDeviceResume()
    {
        if (CrossDeviceResumeSong != null)
        {
            _dismissedCrossDeviceVideoId = CrossDeviceResumeSong.VideoId;
        }
        HasCrossDeviceResumeSong = false;
    }

    public async Task LoadHomeRecommendationsAsync()
    {
        try
        {
            await _ytService.EnsureInitializedAsync();
            var sections = await _ytService.GetHomeSectionsAsync();

            // Optimalizace: Extrahovat skladby přímo ze získaných sekcí bez zbytečného duplicitního volání sítě
            List<SongModel>? homeSongs = null;
            if (sections != null && sections.Count > 0)
            {
                homeSongs = sections.SelectMany(s => s.Items)
                                    .Where(i => i.Song != null)
                                    .Select(i => i.Song!)
                                    .GroupBy(s => s.VideoId)
                                    .Select(g => g.First())
                                    .Take(40)
                                    .ToList();
            }

            if (homeSongs == null || homeSongs.Count == 0)
            {
                homeSongs = await _ytService.GetHomeRecommendationsAsync();
            }
            
            // Pokud Youtube vrátí prázdný seznam (např. u nepřihlášených účtů), uděláme fallback search
            if ((homeSongs == null || homeSongs.Count == 0) && (sections == null || sections.Count == 0))
            {
                homeSongs = await _ytService.SearchSongsAsync("Top 100 hitů");
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                // Synchronizovat parametry z YouTube Music chips
                if (_ytService.HomeMoodChips.Count > 0)
                {
                    foreach (var chip in _ytService.HomeMoodChips)
                    {
                        var existing = MoodFilters.FirstOrDefault(m => string.Equals(m.Title, chip.Key, StringComparison.OrdinalIgnoreCase));
                        if (existing != null)
                        {
                            existing.Params = chip.Value;
                        }
                    }
                }

                HomeSections.Clear();
                if (sections != null && sections.Count > 0)
                {
                    foreach (var s in sections) HomeSections.Add(s);
                    HasHomeSections = true;
                }
                else
                {
                    HasHomeSections = false;
                }

                HomeRecommendations.Clear();
                if (homeSongs != null)
                {
                    foreach (var h in homeSongs) HomeRecommendations.Add(h);
                }

                RefreshSpotlightAndTrending();
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Chyba při stahování doporučení: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task RefreshHomeAsync()
    {
        if (IsBusy) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsBusy = true;
            StatusMessage = "Obnovuji domovskou obrazovku...";
        });

        try
        {
            // Reset aktivních filtrů nálady na výchozí zobrazení
            foreach (var mf in MoodFilters)
            {
                mf.IsSelected = false;
            }

            await LoadHomeRecommendationsAsync();
            await CheckCrossDeviceResumeAsync();

            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = "Domovská obrazovka byla obnovena 🎶";
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Chyba při obnovení domovské obrazovky: {ex.Message}";
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                IsBusy = false;
            });
        }
    }

    [RelayCommand]
    public async Task RefreshCurrentViewAsync()
    {
        if (CurrentView == "Library")
        {
            await RefreshLibraryAsync();
        }
        else if (CurrentView == "Explore")
        {
            await LoadExploreDataAsync();
        }
        else if (CurrentView == "Profile")
        {
            await LoadUserProfileAsync();
        }
        else if (CurrentView == "Artist" && CurrentArtist != null)
        {
            await OpenArtistInternalAsync(CurrentArtist.Id, CurrentArtist.Name, recordHistory: false);
        }
        else if (CurrentView == "Playlist" && CurrentPlaylist != null)
        {
            await OpenPlaylistInternalAsync(CurrentPlaylist, recordHistory: false);
        }
        else
        {
            await RefreshHomeAsync();
        }
    }

    [RelayCommand]
    public void NextHeroSpotlight()
    {
        if (HeroSpotlightItems.Count == 0) return;
        HeroSpotlightIndex = (HeroSpotlightIndex + 1) % HeroSpotlightItems.Count;
        UpdateFeaturedSpotlight();
    }

    [RelayCommand]
    public void PreviousHeroSpotlight()
    {
        if (HeroSpotlightItems.Count == 0) return;
        HeroSpotlightIndex = (HeroSpotlightIndex - 1 + HeroSpotlightItems.Count) % HeroSpotlightItems.Count;
        UpdateFeaturedSpotlight();
    }

    public void SelectHeroSpotlight(int index)
    {
        if (index >= 0 && index < HeroSpotlightItems.Count)
        {
            HeroSpotlightIndex = index;
            UpdateFeaturedSpotlight();
        }
    }

    private void UpdateFeaturedSpotlight()
    {
        if (HeroSpotlightItems.Count > 0 && HeroSpotlightIndex >= 0 && HeroSpotlightIndex < HeroSpotlightItems.Count)
        {
            FeaturedSpotlightSong = HeroSpotlightItems[HeroSpotlightIndex];
            FeaturedSpotlightTitle = FeaturedSpotlightSong.Title;
            FeaturedSpotlightSubtitle = $"{FeaturedSpotlightSong.Artist} • Doporučeno pro vás";
            FeaturedSpotlightThumbnail = FeaturedSpotlightSong.ThumbnailUrl;
        }
        else
        {
            FeaturedSpotlightTitle = "Melodium Mix";
            FeaturedSpotlightSubtitle = "Poslouchejte své oblíbené skladby bez reklam a omezení";
            FeaturedSpotlightThumbnail = null;
        }
    }

    [RelayCommand]
    public async Task PlayFeaturedSpotlightAsync()
    {
        if (FeaturedSpotlightSong != null)
        {
            await PlaySongAsync(FeaturedSpotlightSong);
        }
        else if (HomeRecommendations.Count > 0)
        {
            await PlaySongAsync(HomeRecommendations[0]);
        }
        else if (ExploreCharts.Count > 0)
        {
            await PlayAllExploreChartsAsync();
        }
    }

    [RelayCommand]
    public void NextTrendingSongs()
    {
        if (HomeRecommendations.Count <= 6) return;
        _trendingSongsOffset = (_trendingSongsOffset + 6) % HomeRecommendations.Count;
        RefreshTrendingSongs();
    }

    [RelayCommand]
    public void PreviousTrendingSongs()
    {
        if (HomeRecommendations.Count <= 6) return;
        _trendingSongsOffset = (_trendingSongsOffset - 6 + HomeRecommendations.Count) % HomeRecommendations.Count;
        RefreshTrendingSongs();
    }

    public void RefreshTrendingSongs()
    {
        TrendingSongs.Clear();
        if (HomeRecommendations.Count == 0) return;
        var count = Math.Min(6, HomeRecommendations.Count);
        for (int i = 0; i < count; i++)
        {
            int idx = (_trendingSongsOffset + i) % HomeRecommendations.Count;
            TrendingSongs.Add(HomeRecommendations[idx]);
        }
    }

    [RelayCommand]
    public void NextTrendingAlbums()
    {
        var allItems = HomeSections.SelectMany(s => s.Items).Where(i => i.IsPlaylist || i.IsAlbum).ToList();
        if (allItems.Count <= 6) return;
        _trendingAlbumsOffset = (_trendingAlbumsOffset + 6) % allItems.Count;
        RefreshTrendingAlbums(allItems);
    }

    [RelayCommand]
    public void PreviousTrendingAlbums()
    {
        var allItems = HomeSections.SelectMany(s => s.Items).Where(i => i.IsPlaylist || i.IsAlbum).ToList();
        if (allItems.Count <= 6) return;
        _trendingAlbumsOffset = (_trendingAlbumsOffset - 6 + allItems.Count) % allItems.Count;
        RefreshTrendingAlbums(allItems);
    }

    public void RefreshTrendingAlbums(List<HomeItemModel>? allItems = null)
    {
        TrendingAlbumsAndPlaylists.Clear();
        allItems ??= HomeSections.SelectMany(s => s.Items).Where(i => i.IsPlaylist || i.IsAlbum).ToList();
        if (allItems.Count == 0)
        {
            allItems = HomeSections.SelectMany(s => s.Items).ToList();
        }
        if (allItems.Count == 0) return;
        var count = Math.Min(6, allItems.Count);
        for (int i = 0; i < count; i++)
        {
            int idx = (_trendingAlbumsOffset + i) % allItems.Count;
            TrendingAlbumsAndPlaylists.Add(allItems[idx]);
        }
    }

    public void RefreshSpotlightAndTrending()
    {
        HeroSpotlightItems.Clear();
        foreach (var s in HomeRecommendations.Take(5))
        {
            HeroSpotlightItems.Add(s);
        }
        HeroSpotlightIndex = 0;
        UpdateFeaturedSpotlight();
        _trendingSongsOffset = 0;
        RefreshTrendingSongs();
        _trendingAlbumsOffset = 0;
        RefreshTrendingAlbums();
    }

    public async Task LoadLibraryAsync()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsBusy = true;
            StatusMessage = "Načítám knihovnu...";
        });
        try
        {
            await _ytService.EnsureInitializedAsync();

            // Uživatelský profil na pozadí bez blokování knihovny
            _ = Task.Run(async () =>
            {
                try
                {
                    var profile = await _ytService.GetAccountProfileFullAsync();
                    if (profile != null && !string.IsNullOrEmpty(profile.Name))
                    {
                        ApplyAccountProfileToUi(profile);
                    }
                }
                catch { }
            });

            // Fáze 1 (prioritní): Playlisty a oblíbené skladby (zobrazují se v postranním panelu)
            IsLikedSongsLoading = true;
            var playlistsTask = _ytService.GetLibraryPlaylistsAsync();
            var likedTask = _ytService.GetLikedSongsAsync();

            await Task.WhenAll(playlistsTask, likedTask);
            var playlists = await playlistsTask;
            var likedDetails = await likedTask;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                LikedSongs.Clear();
                if (likedDetails?.Songs != null)
                {
                    foreach (var ls in likedDetails.Songs) LikedSongs.Add(ls);
                    LikedSongsCount = likedDetails.Playlist.SongCount > 0 ? likedDetails.Playlist.SongCount : LikedSongs.Count;
                }
                IsLikedSongsLoading = false;

                LibraryPlaylists.Clear();
                foreach (var p in playlists) LibraryPlaylists.Add(p);
                UpdateEditablePlaylists();
            });

            // Fáze 2: Skladby, alba a interpreti
            var songsTask = _ytService.GetLibrarySongsAsync();
            var albumsTask = _ytService.GetLibraryAlbumsAsync();
            var artistsTask = _ytService.GetLibraryArtistsAsync();

            await Task.WhenAll(songsTask, albumsTask, artistsTask);
            var songs = await songsTask;
            var albums = await albumsTask;
            var artists = await artistsTask;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                LibrarySongs.Clear();
                foreach (var s in songs) LibrarySongs.Add(s);
                if (LibrarySongs.Count == 0 && LikedSongs.Count > 0)
                {
                    foreach (var ls in LikedSongs) LibrarySongs.Add(ls);
                }

                LibraryAlbums.Clear();
                foreach (var a in albums) LibraryAlbums.Add(a);

                LibraryArtists.Clear();
                foreach (var art in artists) LibraryArtists.Add(art);

                StatusMessage = TextStatusLibraryLoaded;
            });

            _ = Task.Run(() => GenerateLibraryRecommendationsAsync(LibrarySongs.ToList(), artists.ToList(), albums.ToList(), playlists.ToList()));
        }
        catch (Exception ex)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StatusMessage = $"Chyba při stahování knihovny: {ex.Message}";
            });
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                IsBusy = false;
            });
        }
    }

    [RelayCommand]
    public async Task RefreshLibraryAsync()
    {
        await LoadLibraryAsync();
    }

    private readonly SemaphoreSlim _libraryRefreshLock = new(1, 1);

    public async Task RefreshLibrarySilentlyAsync()
    {
        if (!await _libraryRefreshLock.WaitAsync(0))
        {
            return;
        }

        try
        {
            await Task.Delay(500);
            await _ytService.EnsureInitializedAsync();

            var playlistsTask = _ytService.GetLibraryPlaylistsAsync();
            var likedTask = _ytService.GetLikedSongsAsync();
            var songsTask = _ytService.GetLibrarySongsAsync();
            var albumsTask = _ytService.GetLibraryAlbumsAsync();
            var artistsTask = _ytService.GetLibraryArtistsAsync();

            await Task.WhenAll(playlistsTask, likedTask, songsTask, albumsTask, artistsTask);

            var playlists = await playlistsTask;
            var likedDetails = await likedTask;
            var songs = await songsTask;
            var albums = await albumsTask;
            var artists = await artistsTask;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (likedDetails?.Songs != null)
                {
                    LikedSongs.Clear();
                    foreach (var ls in likedDetails.Songs) LikedSongs.Add(ls);
                    LikedSongsCount = likedDetails.Playlist.SongCount > 0 ? likedDetails.Playlist.SongCount : LikedSongs.Count;
                }

                if (playlists != null && playlists.Count > 0)
                {
                    LibraryPlaylists.Clear();
                    foreach (var p in playlists) LibraryPlaylists.Add(p);
                    UpdateEditablePlaylists();
                }

                if (songs != null && songs.Count > 0)
                {
                    LibrarySongs.Clear();
                    foreach (var s in songs) LibrarySongs.Add(s);
                }
                else if (LikedSongs.Count > 0)
                {
                    LibrarySongs.Clear();
                    foreach (var ls in LikedSongs) LibrarySongs.Add(ls);
                }

                if (albums != null && albums.Count > 0)
                {
                    LibraryAlbums.Clear();
                    foreach (var a in albums) LibraryAlbums.Add(a);
                }

                if (artists != null && artists.Count > 0)
                {
                    LibraryArtists.Clear();
                    foreach (var art in artists) LibraryArtists.Add(art);
                }
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RefreshLibrarySilently] Error: {ex.Message}");
        }
        finally
        {
            _libraryRefreshLock.Release();
        }
    }

    public async Task GenerateLibraryRecommendationsAsync(List<SongModel> userSongs, List<ArtistModel> userArtists, List<AlbumModel> userAlbums, List<PlaylistModel> userPlaylists)
    {
        // Původní kontrola byla: if (userSongs == null || userSongs.Count == 0) return;
        // Ale uživatel může mít knihovnu interpretů a alb místo jednotlivých skladeb.
        if ((userSongs == null || userSongs.Count == 0) && 
            (userArtists == null || userArtists.Count == 0) &&
            (userAlbums == null || userAlbums.Count == 0) &&
            (userPlaylists == null || userPlaylists.Count == 0)) 
            return;

        try
        {
            // 1. Najít nejoblíbenější interprety nebo přímo odebírané interprety
            var seedArtists = new HashSet<string>();
            
            if (userSongs != null && userSongs.Count > 0)
            {
                var topFromSongs = userSongs
                    .GroupBy(s => s.Artist)
                    .OrderByDescending(g => g.Count())
                    .Take(5)
                    .Select(g => g.Key);
                foreach (var a in topFromSongs) seedArtists.Add(a);
            }

            if (userArtists != null && userArtists.Count > 0)
            {
                var topFromArtists = userArtists.Take(5).Select(a => a.Name);
                foreach (var a in topFromArtists) seedArtists.Add(a);
            }

            if (userAlbums != null && userAlbums.Count > 0)
            {
                var topFromAlbums = userAlbums.Take(5).Select(a => a.ArtistName);
                foreach (var a in topFromAlbums) { if (!string.IsNullOrEmpty(a) && a != "Neznámý interpret") seedArtists.Add(a); }
            }

            if (seedArtists.Count == 0) return;

            // 2. Získat náhodné songy od těchto interpretů a z nich stáhnout UpNext
            var rng = new Random();
            var allRecommendedSongs = new List<SongModel>();
            
            var artistsList = seedArtists.OrderBy(x => rng.Next()).Take(3).ToList();

            foreach (var artist in artistsList)
            {
                // Najít seed písničku (buď tu co uživatel má, nebo prohledat daného interpreta)
                string seedVideoId = null;
                var artistSongs = userSongs?.Where(s => s.Artist == artist).ToList();
                
                if (artistSongs != null && artistSongs.Count > 0)
                {
                    seedVideoId = artistSongs[rng.Next(artistSongs.Count)].VideoId;
                }
                else
                {
                    // Pokud uživatel má jen interpreta v knihovně, najdeme jeho hit
                    var searchRes = await _ytService.SearchSongsAsync(artist);
                    if (searchRes.Count > 0)
                    {
                        seedVideoId = searchRes[0].VideoId;
                    }
                }

                if (!string.IsNullOrEmpty(seedVideoId))
                {
                    var radioSongs = await _ytService.GetUpNextRadioAsync(seedVideoId);
                    allRecommendedSongs.AddRange(radioSongs);
                }
            }

            // 3. Odstranit duplicity a skladby, které už uživatel má v knihovně
            var libraryVideoIds = new HashSet<string>(userSongs?.Select(s => s.VideoId) ?? Enumerable.Empty<string>());
            
            var finalSongs = allRecommendedSongs
                .Where(s => !libraryVideoIds.Contains(s.VideoId))
                .GroupBy(s => s.VideoId)
                .Select(g => g.First())
                .OrderBy(x => rng.Next()) // Zamíchat
                .Take(20)
                .ToList();

            MainThread.BeginInvokeOnMainThread(() =>
            {
                LibraryBasedRecommendations.Clear();
                foreach (var s in finalSongs) LibraryBasedRecommendations.Add(s);

                HasPersonalizedRecommendations = LibraryBasedRecommendations.Count > 0;
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Chyba při generování doporučení: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task StartMixAsync(SongModel? song)
    {
        if (song == null) return;
        
        // Zastavit aktuální přehrávání
        _audioService.Stop();
        
        // Vyčistit frontu
        PlaybackQueue.Clear();
        _originalQueue.Clear();
        CurrentQueueIndex = 0;
        
        // Přidat na první místo
        PlaybackQueue.Add(song);
        _originalQueue.Add(song);
        
        // Nyní rovnou spustíme přehrávání aktuální skladby, nekonečná fronta
        // se postará o zbytek jakmile se přehraje (PlaybackQueue.Count - 0 <= 3)
        await PlayQueueCurrentSongAsync();
        
        // Přepneme view na Frontu
        IsFullScreenPlayerVisible = true;
    }

    [RelayCommand]
    private void PlaySongNext(SongModel? song)
    {
        if (song == null) return;
        if (PlaybackQueue.Any(s => s.VideoId == song.VideoId))
        {
            StatusMessage = $"Skladba '{song.Title}' už ve frontě je.";
            return;
        }
        
        if (PlaybackQueue.Count == 0)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
            CurrentQueueIndex = 0;
            _ = PlayQueueCurrentSongAsync();
        }
        else
        {
            // Vložíme ihned za právě hrající skladbu
            PlaybackQueue.Insert(CurrentQueueIndex + 1, song);
            _originalQueue.Add(song);
            StatusMessage = $"Skladba '{song.Title}' zařazena jako další.";
        }
    }

    [RelayCommand]
    private void AddToQueue(SongModel? song)
    {
        if (song == null) return;
        if (PlaybackQueue.Any(s => s.VideoId == song.VideoId))
        {
            StatusMessage = $"Skladba '{song.Title}' už ve frontě je.";
            return;
        }
        
        if (PlaybackQueue.Count == 0)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
            CurrentQueueIndex = 0;
            _ = PlayQueueCurrentSongAsync();
        }
        else
        {
            // Vložíme na konec
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
            StatusMessage = $"Skladba '{song.Title}' přidána na konec fronty.";
        }
    }

    private SongModel? _draggedSong;

    [RelayCommand]
    private void DragStarting(SongModel? song)
    {
        _draggedSong = song;
    }

    [RelayCommand]
    private void Drop(SongModel? targetSong)
    {
        if (_draggedSong == null || targetSong == null || _draggedSong == targetSong)
        {
            _draggedSong = null;
            return;
        }

        int oldIndex = PlaybackQueue.IndexOf(_draggedSong);
        int newIndex = PlaybackQueue.IndexOf(targetSong);
        
        if (oldIndex >= 0 && newIndex >= 0)
        {
            PlaybackQueue.Move(oldIndex, newIndex);
            
            // Sync _originalQueue
            var origOldIndex = _originalQueue.IndexOf(_draggedSong);
            if (origOldIndex >= 0)
            {
                _originalQueue.RemoveAt(origOldIndex);
                var targetOrigIndex = _originalQueue.IndexOf(targetSong);
                if (targetOrigIndex >= 0)
                {
                    if (oldIndex > newIndex)
                        _originalQueue.Insert(targetOrigIndex, _draggedSong);
                    else
                        _originalQueue.Insert(targetOrigIndex + 1, _draggedSong);
                }
                else
                {
                    _originalQueue.Add(_draggedSong);
                }
            }

            // Sync CurrentQueueIndex if we moved the currently playing song, 
            // or if we moved a song before/after the currently playing song.
            if (CurrentSong != null)
            {
                CurrentQueueIndex = PlaybackQueue.IndexOf(CurrentSong);
            }
        }
        
        _draggedSong = null;
    }

    // --- Nové YT Music Web funkce: Like/Dislike, Mute, Explore & Nálady 🎶 ---

    [RelayCommand]
    public async Task ToggleLikeCurrentSongAsync()
    {
        if (CurrentSong == null) return;
        var song = CurrentSong;
        song.IsLiked = !song.IsLiked;
        IsCurrentSongLiked = song.IsLiked;

        if (song.IsLiked)
        {
            StatusMessage = $"Přidáno do Oblíbených ❤️: {song.Title}";
            if (!LikedSongs.Any(s => s.VideoId == song.VideoId))
            {
                LikedSongs.Insert(0, song);
                LikedSongsCount = LikedSongs.Count;
            }
            if (!LibrarySongs.Any(s => s.VideoId == song.VideoId))
            {
                LibrarySongs.Insert(0, song);
            }
            await _ytService.LikeSongAsync(song.VideoId);
        }
        else
        {
            StatusMessage = $"Odebráno z Oblíbených: {song.Title}";
            var existingLiked = LikedSongs.FirstOrDefault(s => s.VideoId == song.VideoId);
            if (existingLiked != null)
            {
                LikedSongs.Remove(existingLiked);
                LikedSongsCount = LikedSongs.Count;
            }
            var existingLib = LibrarySongs.FirstOrDefault(s => s.VideoId == song.VideoId);
            if (existingLib != null)
            {
                LibrarySongs.Remove(existingLib);
            }
            await _ytService.RemoveLikeAsync(song.VideoId);
        }

        _ = Task.Run(RefreshLibrarySilentlyAsync);
    }

    [RelayCommand]
    public async Task DislikeCurrentSongAsync()
    {
        if (CurrentSong == null) return;
        var song = CurrentSong;
        song.IsLiked = false;
        IsCurrentSongLiked = false;
        var existingLiked = LikedSongs.FirstOrDefault(s => s.VideoId == song.VideoId);
        if (existingLiked != null)
        {
            LikedSongs.Remove(existingLiked);
            LikedSongsCount = LikedSongs.Count;
        }
        StatusMessage = $"Skladba '{song.Title}' označena jako Nelíbí se 👎";
        await _ytService.DislikeSongAsync(song.VideoId);
        _ = Task.Run(RefreshLibrarySilentlyAsync);
        await PlayNextSongAsync();
    }

    private double _previousVolume = 0.5;

    [RelayCommand]
    public void ToggleMute()
    {
        if (Volume > 0.001)
        {
            _previousVolume = Volume;
            Volume = 0;
            StatusMessage = "Zvuk ztlumen (Mute).";
        }
        else
        {
            Volume = _previousVolume > 0.01 ? _previousVolume : 0.5;
            StatusMessage = $"Hlasitost obnovena: {(int)(Volume * 100)}%";
        }
    }

    [RelayCommand]
    public async Task SetSearchFilterAsync(string filter)
    {
        SelectedSearchFilter = filter;
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            await PerformSearchAsync();
        }
    }

    [RelayCommand]
    public async Task LoadExploreDataAsync()
    {
        if (ExploreCharts.Count > 0 && MoodCategories.Count > 0) return;

        IsExploreLoading = true;
        StatusMessage = "Načítám Objevovat & Žebříčky 🎶...";

        try
        {
            if (MoodCategories.Count == 0)
            {
                MoodCategories.Add(new() { Title = "Relax & Chill", Icon = "🧘", Description = "Klidné melodie, lo-fi a ambient pro odpočinek", Query = "Relax", GradientStart = "#20B2AA", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Energie", Icon = "⚡", Description = "Povzbuzující rytmy, dance a vysoká energie", Query = "Energie", GradientStart = "#FF8C00", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Cvičení & Workout", Icon = "🏋️", Description = "Motivace do posilovny a rychlé tempo", Query = "Cvičení", GradientStart = "#E63946", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Soustředění & Práce", Icon = "🧠", Description = "Lo-Fi a instrumentální hudba na studium", Query = "Soustředění", GradientStart = "#457B9D", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Párty & Klub", Icon = "🎉", Description = "Největší taneční hity na večírek", Query = "Párty", GradientStart = "#9D4EDD", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Rock & Metal", Icon = "🎸", Description = "Kytary, klasický rock i moderní metal", Query = "Rock", GradientStart = "#D62828", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Pop & Hity", Icon = "🎤", Description = "Aktuální globální a domácí popové žebříčky", Query = "Pop", GradientStart = "#FF006E", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Hip-Hop & Rap", Icon = "🎧", Description = "Trap, boom bap a moderní rapové beaty", Query = "Hip-Hop", GradientStart = "#FB5607", GradientEnd = "#1E202C" });
                MoodCategories.Add(new() { Title = "Elektronika & EDM", Icon = "🎹", Description = "Synthwave, house, techno a electro", Query = "Elektronika", GradientStart = "#28C6D0", GradientEnd = "#1E202C" });
            }

            var charts = await _ytService.GetExploreChartsAsync();
            ExploreCharts.Clear();
            foreach (var s in charts)
            {
                ExploreCharts.Add(s);
            }
            StatusMessage = $"Objevovat: Načteno {charts.Count} skladeb v žebříčcích 🎶.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Chyba při načítání Explore: {ex.Message}";
        }
        finally
        {
            IsExploreLoading = false;
        }
    }

    [RelayCommand]
    public async Task PlayAllExploreChartsAsync()
    {
        if (ExploreCharts.Count == 0) return;
        PlaybackQueue.Clear();
        _originalQueue.Clear();
        foreach (var song in ExploreCharts)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }
        CurrentQueueIndex = 0;
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task ShuffleExploreChartsAsync()
    {
        if (ExploreCharts.Count == 0) return;
        PlaybackQueue.Clear();
        _originalQueue.Clear();
        foreach (var song in ExploreCharts)
        {
            PlaybackQueue.Add(song);
            _originalQueue.Add(song);
        }
        CurrentQueueIndex = 0;
        IsShuffle = true;
        ApplyShuffle();
        await PlayQueueCurrentSongAsync();
    }

    [RelayCommand]
    public async Task PlayMoodAsync(MoodModel? mood)
    {
        if (mood == null) return;
        IsBusy = true;
        StatusMessage = $"Načítám náladu: {mood.Title} 🎶...";
        try
        {
            var songs = await _ytService.GetMoodSongsAsync(mood.Query);
            if (songs.Count > 0)
            {
                PlaybackQueue.Clear();
                _originalQueue.Clear();
                foreach (var s in songs)
                {
                    PlaybackQueue.Add(s);
                    _originalQueue.Add(s);
                }
                CurrentQueueIndex = 0;
                await PlayQueueCurrentSongAsync();
            }
            else
            {
                StatusMessage = $"Pro náladu {mood.Title} nebyly nalezeny žádné skladby.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Chyba při přehrávání nálady: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SelectMoodAsync(string mood)
    {
        if (string.IsNullOrWhiteSpace(mood)) return;

        // Toggle: pokud uživatel klikne na již aktivní náladu (která není "Vše"), vrátíme se zpět na "Vše"
        if (string.Equals(SelectedMood, mood, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mood, "Vše", StringComparison.OrdinalIgnoreCase))
        {
            mood = "Vše";
        }

        SelectedMood = mood;
        foreach (var f in MoodFilters)
        {
            f.IsSelected = string.Equals(f.Title, mood, StringComparison.OrdinalIgnoreCase);
        }

        IsBusy = true;
        StatusMessage = mood == "Vše" ? "Načítám domovskou stránku 🎶..." : $"Načítám hudbu pro: {mood} 🎶...";
        try
        {
            if (string.Equals(mood, "Vše", StringComparison.OrdinalIgnoreCase))
            {
                TextRecommendedMusic = "Doporučená hudba >";
                await LoadHomeRecommendationsAsync();
            }
            else
            {
                TextRecommendedMusic = $"Doporučená hudba pro: {mood}";
                var sections = await _ytService.GetMoodHomeSectionsAsync(mood);
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    HomeSections.Clear();
                    if (sections != null && sections.Count > 0)
                    {
                        foreach (var s in sections) HomeSections.Add(s);
                        HasHomeSections = true;
                    }
                    else
                    {
                        HasHomeSections = false;
                    }

                    HomeRecommendations.Clear();
                    var songSection = sections?.FirstOrDefault(s => s.Items.Any(i => i.IsSong));
                    if (songSection != null)
                    {
                        foreach (var item in songSection.Items.Where(i => i.Song != null))
                        {
                            HomeRecommendations.Add(item.Song!);
                        }
                    }
                    RefreshSpotlightAndTrending();
                });
                StatusMessage = $"Nálada '{mood}' načtena 🎶.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Chyba při načítání nálady: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
