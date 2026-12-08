using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Melodium.Models;

public enum CastTransportMode
{
    Auto,
    YouTubeMdx,
    DefaultAudioReceiver
}

public enum CastProtocolType
{
    GoogleCast = 0,
    DlnaUpnp = 1,
    DialYouTube = 2,
    YouTubeLoungeTvCode = 3
}

public partial class CastDeviceModel : ObservableObject
{
    public string Id { get; set; } = string.Empty;
    public string FriendlyName { get; set; } = "Vzdálené zařízení";
    public string ModelName { get; set; } = string.Empty;
    public string Manufacturer { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; } = 8009;
    public bool HasVideoOut { get; set; } = true;
    public bool HasAudioOut { get; set; } = true;
    public bool IsManual { get; set; }
    public bool IsSaved { get; set; }

    public CastProtocolType Protocol { get; set; } = CastProtocolType.GoogleCast;

    // DLNA / UPnP MediaRenderer (Xbox Media Player / AirReceiver / Kodi / DLNA reproduktory)
    public string? DlnaAvTransportUrl { get; set; }
    public string? DlnaRenderingControlUrl { get; set; }

    // DIAL / YouTube Lounge (Xbox YouTube app, PS4/PS5, Smart TV, TV kód)
    public string? DialApplicationUrl { get; set; }
    public string? LoungeScreenId { get; set; }
    public string? LoungeToken { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    public bool IsXboxOrConsole =>
        FriendlyName.Contains("Xbox", StringComparison.OrdinalIgnoreCase) ||
        ModelName.Contains("Xbox", StringComparison.OrdinalIgnoreCase) ||
        Manufacturer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
        FriendlyName.Contains("PlayStation", StringComparison.OrdinalIgnoreCase) ||
        ModelName.Contains("PlayStation", StringComparison.OrdinalIgnoreCase);

    public string DeviceGlyph => Protocol switch
    {
        CastProtocolType.DlnaUpnp => IsXboxOrConsole ? "\uE7FC" : "\uE7F5",
        CastProtocolType.DialYouTube or CastProtocolType.YouTubeLoungeTvCode => IsXboxOrConsole ? "\uE7FC" : "\uE7F4",
        _ => HasVideoOut ? "\uE7F4" : "\uE7F5"
    };

    public string DeviceTypeLabel => Protocol switch
    {
        CastProtocolType.DlnaUpnp => IsXboxOrConsole
            ? "Xbox • DLNA Audio (přímý stream)"
            : (string.IsNullOrWhiteSpace(ModelName) ? "DLNA / UPnP přehrávač" : $"{ModelName} • DLNA Audio"),
        CastProtocolType.DialYouTube => IsXboxOrConsole
            ? "Xbox / Konzole • YouTube (DIAL)"
            : (string.IsNullOrWhiteSpace(ModelName) ? "TV • YouTube (DIAL)" : $"{ModelName} • YouTube DIAL"),
        CastProtocolType.YouTubeLoungeTvCode => IsXboxOrConsole
            ? "Xbox • YouTube (TV kód)"
            : "YouTube TV / Konzole (TV kód)",
        _ => HasVideoOut
            ? (string.IsNullOrWhiteSpace(ModelName) ? "TV / Chromecast (YouTube MDX)" : $"{ModelName} • TV / MDX")
            : (string.IsNullOrWhiteSpace(ModelName) ? "Chytrý reproduktor (Audio Cast)" : $"{ModelName} • Audio Cast")
    };

    public string Subtitle => string.IsNullOrWhiteSpace(IpAddress)
        ? DeviceTypeLabel
        : $"{DeviceTypeLabel} ({IpAddress})";
}

public class SavedLoungeTarget
{
    public string ScreenId { get; set; } = string.Empty;
    public string FriendlyName { get; set; } = "Xbox / TV";
    public string? LoungeToken { get; set; }
}

public class CastPlaybackState
{
    public bool IsConnected { get; set; }
    public bool IsPlaying { get; set; }
    public double CurrentTimeSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public double Volume { get; set; } = 0.5;
    public bool IsMuted { get; set; }
    public string? ActiveAppName { get; set; }
    public string? ActiveTransportLabel { get; set; }
}

public enum LoungeCommandType
{
    SetPlaylist,
    UpdatePlaylist,
    Play,
    Pause,
    Stop,
    Next,
    Previous,
    SeekTo,
    SetVolume,
    AddVideo,
    RemoveVideo,
    ClearPlaylist,
    GetNowPlaying
}

public class LoungeRemoteCommand
{
    public LoungeCommandType Type { get; set; }
    public string? VideoId { get; set; }
    public string? PlaylistId { get; set; }
    public List<string> VideoIds { get; set; } = new();
    public int CurrentIndex { get; set; }
    public double SeekSeconds { get; set; }
    public int VolumePercent { get; set; }
}
