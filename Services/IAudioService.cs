using System;
using System.Threading;
using System.Threading.Tasks;

namespace Melodium.Services;

public interface IAudioService
{
    bool IsPlaying { get; }
    float Volume { get; set; }

    event Action<TimeSpan, TimeSpan>? PositionChanged;
    event Action? MediaEnded;
    event Action<bool>? PlaybackStateChanged;
    event Action<string>? PlaybackError;

    // Windows System Media Transport Controls (Notifikační centrum, mediální klávesy, Bluetooth sluchátka)
    event Action? MediaPlayRequested;
    event Action? MediaPauseRequested;
    event Action? MediaStopRequested;
    event Action? MediaNextRequested;
    event Action? MediaPreviousRequested;
    event Action<TimeSpan>? MediaSeekRequested;
    event Action<bool>? MediaShuffleRequested;
    event Action<int>? MediaRepeatRequested;

    Task PlayFromUrlAsync(string streamUrl, CancellationToken cancellationToken, Action<string>? statusCallback = null, string? videoId = null);
    Task PlayFileAsync(string filePath, Action<string>? statusCallback = null);
    bool TryGetCachedAudio(string videoId, out string filePath);
    Task PrefetchSongAsync(string videoId, string streamUrl, CancellationToken cancellationToken = default);
    void Play();
    void Pause();
    void Stop();
    void SeekTo(TimeSpan position);

    void UpdateMediaMetadata(string title, string artist, string? thumbnailUrl, bool canPrevious = true, bool canNext = true);
    void UpdateMediaModes(bool isShuffle, int repeatMode);
    void UpdateMediaPlaybackStatus(bool isPlaying, bool isStopped = false);
    void ClearMediaMetadata();
}

