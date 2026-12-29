using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Melodium.Services;

public class WindowsAudioService : IAudioService, IDisposable
{
    private static readonly string AudioCacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Melodium", "AudioCache");

    private static readonly HttpClient SharedAudioHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 10,
        EnableMultipleHttp2Connections = true,
        AutomaticDecompression = System.Net.DecompressionMethods.None
    })
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    private readonly MediaPlayer _player;
    private readonly SystemMediaTransportControls _smtc;
    private CancellationTokenSource? _thumbnailCts;
    private InMemoryRandomAccessStream? _currentThumbnailStream;
    private DateTime _lastTimelineUpdateUtc = DateTime.MinValue;
    private DateTime _lastUiPositionEmitUtc = DateTime.MinValue;
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlightDownloads = new(StringComparer.Ordinal);
    private string? _currentTempFile;
    private string? _currentPlayFile;
    private bool _disposed;
    private float _volume = 0.5f;

    // Globální útlum hlasitosti o 30 % napříč celou aplikací (faktor 0.70) pro příjemnější a vyrovnanou poslechovou hladinu
    private const float MasterVolumeFactor = 0.70f;

    public event Action<TimeSpan, TimeSpan>? PositionChanged;
    public event Action? MediaEnded;
    public event Action<bool>? PlaybackStateChanged;
    public event Action<string>? PlaybackError;

    public event Action? MediaPlayRequested;
    public event Action? MediaPauseRequested;
    public event Action? MediaStopRequested;
    public event Action? MediaNextRequested;
    public event Action? MediaPreviousRequested;
    public event Action<TimeSpan>? MediaSeekRequested;
    public event Action<bool>? MediaShuffleRequested;
    public event Action<int>? MediaRepeatRequested;

    static WindowsAudioService()
    {
        try
        {
            Directory.CreateDirectory(AudioCacheDir);
        }
        catch { }
    }

    public WindowsAudioService()
    {
        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            Volume = _volume * MasterVolumeFactor
        };

        // Převezmeme plnou ruční kontrolu nad Windows System Media Transport Controls (SMTC),
        // aby fungovalo přepínání skladeb z notifikačního centra, zamykací obrazovky, klávesnice i Bluetooth sluchátek.
        _player.CommandManager.IsEnabled = false;
        _smtc = _player.SystemMediaTransportControls;
        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsStopEnabled = true;
        _smtc.IsNextEnabled = true;
        _smtc.IsPreviousEnabled = true;
        _smtc.IsFastForwardEnabled = false;
        _smtc.IsRewindEnabled = false;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;

        _smtc.ButtonPressed += OnSmtcButtonPressed;
        _smtc.PlaybackPositionChangeRequested += OnSmtcPositionChangeRequested;
        _smtc.ShuffleEnabledChangeRequested += OnSmtcShuffleChangeRequested;
        _smtc.AutoRepeatModeChangeRequested += OnSmtcRepeatChangeRequested;

        _player.PlaybackSession.PositionChanged += OnPositionChanged;
        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        _player.MediaEnded += OnMediaEnded;
        _player.MediaFailed += OnMediaFailed;
    }

    private void OnSmtcButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        Log($"SMTC ButtonPressed: {args.Button}");
        MainThread.BeginInvokeOnMainThread(() =>
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play:
                    MediaPlayRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    MediaPauseRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Stop:
                    MediaStopRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Next:
                    MediaNextRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    MediaPreviousRequested?.Invoke();
                    break;
            }
        });
    }

    private void OnSmtcPositionChangeRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
    {
        var requested = args.RequestedPlaybackPosition;
        Log($"SMTC Seek requested: {requested}");
        MainThread.BeginInvokeOnMainThread(() =>
        {
            MediaSeekRequested?.Invoke(requested);
        });
    }

    private void OnSmtcShuffleChangeRequested(SystemMediaTransportControls sender, ShuffleEnabledChangeRequestedEventArgs args)
    {
        bool shuffle = args.RequestedShuffleEnabled;
        Log($"SMTC Shuffle requested: {shuffle}");
        MainThread.BeginInvokeOnMainThread(() =>
        {
            MediaShuffleRequested?.Invoke(shuffle);
        });
    }

    private void OnSmtcRepeatChangeRequested(SystemMediaTransportControls sender, AutoRepeatModeChangeRequestedEventArgs args)
    {
        int repeatMode = args.RequestedAutoRepeatMode switch
        {
            MediaPlaybackAutoRepeatMode.List => 1,
            MediaPlaybackAutoRepeatMode.Track => 2,
            _ => 0
        };
        Log($"SMTC Repeat requested: {args.RequestedAutoRepeatMode} -> {repeatMode}");
        MainThread.BeginInvokeOnMainThread(() =>
        {
            MediaRepeatRequested?.Invoke(repeatMode);
        });
    }

    private void UpdateSmtcTimeline(TimeSpan position, TimeSpan duration, bool force = false)
    {
        try
        {
            if (!force && (DateTime.UtcNow - _lastTimelineUpdateUtc).TotalMilliseconds < 950)
                return;

            _lastTimelineUpdateUtc = DateTime.UtcNow;

            var safeDuration = duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
            var safePosition = position >= TimeSpan.Zero
                ? (safeDuration > TimeSpan.Zero && position > safeDuration ? safeDuration : position)
                : TimeSpan.Zero;

            var timeline = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = safePosition,
                MaxSeekTime = safeDuration,
                EndTime = safeDuration
            };
            _smtc.UpdateTimelineProperties(timeline);
        }
        catch { }
    }

    public void UpdateMediaMetadata(string title, string artist, string? thumbnailUrl, bool canPrevious = true, bool canNext = true)
    {
        try
        {
            _smtc.IsEnabled = true;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsStopEnabled = true;
            _smtc.IsPreviousEnabled = canPrevious;
            _smtc.IsNextEnabled = canNext;

            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = string.IsNullOrWhiteSpace(title) ? "Melodium" : title;
            updater.MusicProperties.Artist = string.IsNullOrWhiteSpace(artist) ? "YouTube Music" : artist;
            updater.MusicProperties.AlbumArtist = updater.MusicProperties.Artist;
            updater.MusicProperties.AlbumTitle = "Melodium";
            updater.Update();

            _thumbnailCts?.Cancel();
            _thumbnailCts?.Dispose();
            _thumbnailCts = new CancellationTokenSource();
            var ct = _thumbnailCts.Token;

            _ = LoadSmtcThumbnailAsync(thumbnailUrl, ct);
        }
        catch (Exception ex)
        {
            Log($"SMTC UpdateMediaMetadata error: {ex.Message}");
        }
    }

    private async Task LoadSmtcThumbnailAsync(string? thumbnailUrl, CancellationToken ct)
    {
        try
        {
            InMemoryRandomAccessStream? newStream = null;
            RandomAccessStreamReference? streamRef = null;

            if (SecurityValidators.TryNormalizeSafeHttpImageUrl(thumbnailUrl, out var safeUri) && safeUri != null)
            {
                const int maxThumbBytes = 10 * 1024 * 1024;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, safeUri);
                    req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                    using var resp = await SharedAudioHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (resp.IsSuccessStatusCode &&
                        (!resp.Content.Headers.ContentLength.HasValue || resp.Content.Headers.ContentLength.Value <= maxThumbBytes))
                    {
                        await using var respStream = await resp.Content.ReadAsStreamAsync(ct);
                        using var ms = new MemoryStream();
                        var buf = new byte[16384];
                        int read;
                        bool overflow = false;
                        while ((read = await respStream.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
                        {
                            if (ms.Length + read > maxThumbBytes)
                            {
                                overflow = true;
                                break;
                            }
                            ms.Write(buf, 0, read);
                        }

                        if (!overflow && ms.Length > 0 && !ct.IsCancellationRequested)
                        {
                            var bytes = ms.ToArray();
                            newStream = new InMemoryRandomAccessStream();
                            using (var writer = new DataWriter(newStream.GetOutputStreamAt(0)))
                            {
                                writer.WriteBytes(bytes);
                                await writer.StoreAsync();
                                await writer.FlushAsync();
                                writer.DetachStream();
                            }
                            newStream.Seek(0);
                            streamRef = RandomAccessStreamReference.CreateFromStream(newStream);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    newStream?.Dispose();
                    return;
                }
                catch
                {
                    newStream?.Dispose();
                    newStream = null;
                    streamRef = RandomAccessStreamReference.CreateFromUri(safeUri);
                }
            }

            if (streamRef == null && !ct.IsCancellationRequested)
            {
                try
                {
                    var fallbackLogo = Path.Combine(AppContext.BaseDirectory, "Resources", "Raw", "logo.png");
                    if (File.Exists(fallbackLogo))
                    {
                        var file = await StorageFile.GetFileFromPathAsync(fallbackLogo);
                        streamRef = RandomAccessStreamReference.CreateFromFile(file);
                    }
                }
                catch { }
            }

            if (ct.IsCancellationRequested)
            {
                newStream?.Dispose();
                return;
            }

            if (streamRef != null)
            {
                var oldStream = _currentThumbnailStream;
                _currentThumbnailStream = newStream;

                var updater = _smtc.DisplayUpdater;
                updater.Thumbnail = streamRef;
                updater.Update();

                // Předchozí stream uvolníme s malou prodlevou, až si ho shell přestane číst
                if (oldStream != null)
                {
                    _ = Task.Delay(1500).ContinueWith(_ => { try { oldStream.Dispose(); } catch { } });
                }
            }
        }
        catch { }
    }

    public void UpdateMediaModes(bool isShuffle, int repeatMode)
    {
        try
        {
            _smtc.ShuffleEnabled = isShuffle;
            _smtc.AutoRepeatMode = repeatMode switch
            {
                1 => MediaPlaybackAutoRepeatMode.List,
                2 => MediaPlaybackAutoRepeatMode.Track,
                _ => MediaPlaybackAutoRepeatMode.None
            };
        }
        catch { }
    }

    public void UpdateMediaPlaybackStatus(bool isPlaying, bool isStopped = false)
    {
        try
        {
            _smtc.PlaybackStatus = isStopped
                ? MediaPlaybackStatus.Stopped
                : (isPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused);
        }
        catch { }
    }

    public void ClearMediaMetadata()
    {
        try
        {
            _thumbnailCts?.Cancel();
            _smtc.DisplayUpdater.ClearAll();
            _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
        }
        catch { }
    }

    private void OnPositionChanged(MediaPlaybackSession sender, object args)
    {
        var pos = sender.Position;
        var dur = sender.NaturalDuration;
        UpdateSmtcTimeline(pos, dur);

        var now = DateTime.UtcNow;
        if ((now - _lastUiPositionEmitUtc).TotalMilliseconds < 240)
            return;
        _lastUiPositionEmitUtc = now;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            PositionChanged?.Invoke(pos, dur);
        });
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        _lastUiPositionEmitUtc = DateTime.MinValue;
        try
        {
            _smtc.PlaybackStatus = sender.PlaybackState switch
            {
                MediaPlaybackState.Playing => MediaPlaybackStatus.Playing,
                MediaPlaybackState.Paused => MediaPlaybackStatus.Paused,
                MediaPlaybackState.Buffering or MediaPlaybackState.Opening => MediaPlaybackStatus.Changing,
                _ => MediaPlaybackStatus.Stopped
            };
            UpdateSmtcTimeline(sender.Position, sender.NaturalDuration, force: true);
        }
        catch { }

        MainThread.BeginInvokeOnMainThread(() =>
        {
            PlaybackStateChanged?.Invoke(IsPlaying);
        });
    }

    private void OnMediaEnded(MediaPlayer sender, object args)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            PlaybackStateChanged?.Invoke(false);
            MediaEnded?.Invoke();
        });
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Log($"MediaPlayer Failed: {args.ErrorMessage} (Error: {args.Error})");
            PlaybackError?.Invoke($"Chyba přehrávače: {args.ErrorMessage}");
            PlaybackStateChanged?.Invoke(false);
        });
    }

    public bool IsPlaying => _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            _player.Volume = _volume * MasterVolumeFactor;
        }
    }

    private static void Log(string message)
    {
        var msg = $"[{DateTime.Now:HH:mm:ss.fff}] [WindowsAudioService] {message}\n";
        System.Diagnostics.Debug.WriteLine(msg);
#if DEBUG
        _ = Task.Run(() =>
        {
            try
            {
                var logPath = Path.Combine(Path.GetTempPath(), "ytm_audio_log.txt");
                File.AppendAllText(logPath, msg);
            }
            catch { }
        });
#endif
    }

    public bool TryGetCachedAudio(string videoId, out string filePath)
    {
        filePath = string.Empty;
        if (!SecurityValidators.IsValidVideoId(videoId)) return false;

        try
        {
            var aac = Path.Combine(AudioCacheDir, $"{videoId}.aac");
            if (SecurityValidators.IsPathInsideDirectory(aac, AudioCacheDir) && File.Exists(aac))
            {
                var fi = new FileInfo(aac);
                if (fi.Length > 20_000)
                {
                    filePath = aac;
                    return true;
                }
            }

            var webm = Path.Combine(AudioCacheDir, $"{videoId}.webm");
            if (SecurityValidators.IsPathInsideDirectory(webm, AudioCacheDir) && File.Exists(webm))
            {
                var fi = new FileInfo(webm);
                if (fi.Length > 20_000)
                {
                    filePath = webm;
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    public Task PlayFileAsync(string filePath, Action<string>? statusCallback = null)
    {
        Log($"PlayFileAsync called: {filePath}");

        try
        {
            if (!File.Exists(filePath))
            {
                PlaybackError?.Invoke("Soubor s audiem nenalezen.");
                return Task.CompletedTask;
            }

            Stop();
            _currentPlayFile = filePath;

            try
            {
                File.SetLastAccessTimeUtc(filePath, DateTime.UtcNow);
            }
            catch { }

            statusCallback?.Invoke("Přehrávám (okamžitě z mezipaměti)");

            MainThread.BeginInvokeOnMainThread(() =>
            {
                var source = MediaSource.CreateFromUri(new Uri(filePath));
                _player.Source = source;
                _player.Play();
            });
        }
        catch (Exception ex)
        {
            Log($"ERROR in PlayFileAsync: {ex}");
            PlaybackError?.Invoke($"Chyba přehrávání: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    public async Task PlayFromUrlAsync(string streamUrl, CancellationToken cancellationToken, Action<string>? statusCallback = null, string? videoId = null)
    {
        Log($"PlayFromUrlAsync called. VideoId={videoId}, URL length: {streamUrl?.Length}");

        // 1. Zkontrolovat, zda už nemáme skladbu v lokální mezipaměti
        if (!string.IsNullOrEmpty(videoId) && TryGetCachedAudio(videoId, out var cachedPath))
        {
            Log($"PlayFromUrlAsync: Cache hit pro {videoId} -> okamžité spuštění");
            await PlayFileAsync(cachedPath, statusCallback);
            return;
        }

        Stop();
        CleanupTempFile();

        statusCallback?.Invoke("Stahování audio streamu...");

        string? playPath = null;

        // 2. Pokud skladbu právě stahuje prefetch na pozadí, připojíme se k rozběhnutému stahování místo restartu od 0 %
        if (!string.IsNullOrEmpty(videoId) && _inFlightDownloads.TryGetValue(videoId, out var existingTask))
        {
            try
            {
                playPath = await existingTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                playPath = null;
            }

            if (string.IsNullOrEmpty(playPath) && TryGetCachedAudio(videoId, out var finishedCache))
            {
                playPath = finishedCache;
            }
        }

        if (string.IsNullOrEmpty(playPath))
        {
            playPath = await GetOrStartDownloadAsync(videoId, streamUrl, cancellationToken, statusCallback);
        }

        if (string.IsNullOrEmpty(playPath))
        {
            Log("Download/Process returned null or empty path");
            PlaybackError?.Invoke("Nepodařilo se stáhnout nebo zpracovat audio stream.");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        await PlayFileAsync(playPath, statusCallback);
    }

    public async Task PrefetchSongAsync(string videoId, string streamUrl, CancellationToken cancellationToken = default)
    {
        if (!SecurityValidators.IsValidVideoId(videoId) || !SecurityValidators.IsSafeExternalStreamUrl(streamUrl))
            return;

        if (TryGetCachedAudio(videoId, out _))
            return; // Již v mezipaměti

        try
        {
            Log($"Prefetch: zahajuji stahování pro {videoId}");
            await GetOrStartDownloadAsync(videoId, streamUrl, cancellationToken, statusCallback: null);
            Log($"Prefetch: dokončeno pro {videoId}");
        }
        catch (OperationCanceledException)
        {
            Log($"Prefetch: zrušeno pro {videoId}");
        }
        catch (Exception ex)
        {
            Log($"Prefetch: chyba pro {videoId}: {ex.Message}");
        }
    }

    private Task<string?> GetOrStartDownloadAsync(string? videoId, string streamUrl, CancellationToken ct, Action<string>? statusCallback)
    {
        string? safeVideoId = SecurityValidators.IsValidVideoId(videoId) ? videoId : null;
        if (string.IsNullOrWhiteSpace(safeVideoId))
        {
            return DownloadAndProcessAsync(null, streamUrl, ct, statusCallback);
        }

        var task = _inFlightDownloads.GetOrAdd(safeVideoId, key =>
            Task.Run(async () =>
            {
                try
                {
                    // Použít CancellationToken.None pro sdílené stahování do cache, aby se rozběhnutý prefetch dokončil pro čekající PlayFromUrlAsync
                    return await DownloadAndProcessAsync(key, streamUrl, CancellationToken.None, statusCallback);
                }
                finally
                {
                    _inFlightDownloads.TryRemove(key, out _);
                }
            }));

        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private async Task<string?> DownloadAndProcessAsync(string? videoId, string url, CancellationToken ct, Action<string>? statusCallback)
    {
        string? tempPath = null;
        string? demuxPath = null;

        try
        {
            if (!SecurityValidators.IsSafeExternalStreamUrl(url))
            {
                Log("Download rejected: unsafe stream URL");
                return null;
            }

            const long maxAudioDownloadBytes = 250L * 1024 * 1024; // 250 MB bezpečnostní strop
            string ext = ".m4a";
            if (url.Contains("webm", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("mime=audio%2Fwebm", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".webm";
            }

            var cleanUrl = System.Text.RegularExpressions.Regex.Replace(url, @"(?:&|\?)range=\d+(?:-\d+)?", "");
            Directory.CreateDirectory(AudioCacheDir);

            tempPath = Path.Combine(AudioCacheDir, $"dl_{Guid.NewGuid():N}{ext}");
            _currentTempFile = tempPath;

            const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
            const long chunkSize = 10 * 1024 * 1024;
            long totalRead = 0;
            long? contentLength = null;

            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    long rangeStart = totalRead;
                    long rangeEnd = totalRead + chunkSize - 1;

                    using var request = new HttpRequestMessage(HttpMethod.Get, cleanUrl);
                    request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                    request.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
                    request.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");
                    request.Headers.TryAddWithoutValidation("Accept", "*/*");
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(rangeStart, rangeEnd);

                    using var response = await SharedAudioHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                    if (response.StatusCode != System.Net.HttpStatusCode.OK &&
                        response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                    {
                        response.EnsureSuccessStatusCode();
                    }

                    if (!contentLength.HasValue && response.Content.Headers.ContentRange?.Length.HasValue == true)
                    {
                        contentLength = response.Content.Headers.ContentRange.Length;
                    }
                    if (!contentLength.HasValue && response.Content.Headers.ContentLength.HasValue && response.StatusCode == System.Net.HttpStatusCode.OK)
                    {
                        contentLength = response.Content.Headers.ContentLength;
                    }

                    using var stream = await response.Content.ReadAsStreamAsync(ct);
                    var buffer = new byte[131072];
                    int bytesRead;
                    long chunkRead = 0;

                    while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                    {
                        totalRead += bytesRead;
                        if (totalRead > maxAudioDownloadBytes)
                        {
                            throw new InvalidDataException("Audio stream překročil maximální povolenou velikost.");
                        }
                        await fs.WriteAsync(buffer, 0, bytesRead, ct);
                        chunkRead += bytesRead;

                        if (statusCallback != null && totalRead % (512 * 1024) < 131072)
                        {
                            var mb = totalRead / (1024.0 * 1024.0);
                            if (contentLength.HasValue)
                            {
                                var pct = (totalRead * 100.0) / contentLength.Value;
                                statusCallback.Invoke($"Staženo: {mb:F1} MB ({pct:F0}%)");
                            }
                            else
                            {
                                statusCallback.Invoke($"Staženo: {mb:F1} MB...");
                            }
                        }
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.OK) break;
                    if (chunkRead < chunkSize) break;
                    if (contentLength.HasValue && totalRead >= contentLength.Value) break;
                }
            }

            ct.ThrowIfCancellationRequested();

            var fileInfo = new FileInfo(tempPath);
            if (!fileInfo.Exists || fileInfo.Length < 1000)
            {
                Log($"File too small or doesn't exist: {fileInfo.Length} bytes");
                return null;
            }

            statusCallback?.Invoke("Zpracovávám audio...");
            string processedPath = tempPath;

            // Pokud jde o MP4/M4A, demuxujeme na surový ADTS AAC na pozadí mimo UI vlákno
            if (ext == ".m4a")
            {
                try
                {
                    string src = tempPath;
                    processedPath = await Task.Run(() => FragmentedMp4Demuxer.DemuxToAacFile(src), ct);
                    demuxPath = processedPath;
                }
                catch (Exception demuxEx)
                {
                    Log($"Demux warning (používám původní soubor): {demuxEx.Message}");
                    processedPath = tempPath;
                }
            }

            // Pokud známe validní videoId, uložíme finální soubor do trvalé mezipaměti (s ochranou proti path traversal)
            if (SecurityValidators.IsValidVideoId(videoId))
            {
                string targetExt = processedPath.EndsWith(".aac", StringComparison.OrdinalIgnoreCase) ? ".aac" : ext;
                string finalCachedPath = Path.Combine(AudioCacheDir, $"{videoId}{targetExt}");

                if (SecurityValidators.IsPathInsideDirectory(finalCachedPath, AudioCacheDir))
                {
                    try
                    {
                        if (File.Exists(finalCachedPath))
                        {
                            File.Delete(finalCachedPath);
                        }
                        File.Move(processedPath, finalCachedPath);
                        processedPath = finalCachedPath;
                        _currentTempFile = null;
                    }
                    catch (Exception moveEx)
                    {
                        Log($"Chyba při přesunu do cache ({moveEx.Message}), použije se processedPath.");
                    }

                    // Spustit promazání staré mezipaměti na pozadí
                    _ = Task.Run(PruneCacheIfNeeded);
                }
            }

            return processedPath;
        }
        catch (OperationCanceledException)
        {
            Log("Download cancelled");
            throw;
        }
        catch (Exception ex)
        {
            Log($"Download ERROR: {ex}");
            statusCallback?.Invoke($"Chyba stahování: {ex.Message}");
            return null;
        }
        finally
        {
            // Smazat mezikrok temporary downloadu, pokud byl demuxován nebo přesunut
            try
            {
                if (tempPath != null && File.Exists(tempPath) && tempPath != _currentPlayFile && !tempPath.EndsWith(".aac") && !tempPath.EndsWith(".webm"))
                {
                    File.Delete(tempPath);
                }
            }
            catch { }
        }
    }

    private static void PruneCacheIfNeeded()
    {
        try
        {
            var dir = new DirectoryInfo(AudioCacheDir);
            if (!dir.Exists) return;

            var files = dir.GetFiles();
            long totalBytes = files.Sum(f => f.Length);
            const long maxCacheBytes = 1536L * 1024 * 1024; // 1.5 GB
            const long targetCacheBytes = 1024L * 1024 * 1024; // 1.0 GB

            if (totalBytes > maxCacheBytes)
            {
                // Seřadit od nejstarších podle data posledního přístupu
                var sorted = files.OrderBy(f => f.LastAccessTimeUtc).ToList();
                foreach (var file in sorted)
                {
                    try
                    {
                        // Nesmazat aktivní stahování .tmp
                        if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase)) continue;

                        long sz = file.Length;
                        file.Delete();
                        totalBytes -= sz;
                        if (totalBytes <= targetCacheBytes) break;
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    public void Play()
    {
        Log("Play() called");
        _player.Play();
    }

    public void Pause()
    {
        Log("Pause() called");
        _player.Pause();
    }

    public void Stop()
    {
        Log("Stop() called");
        _player.Pause();
        _player.PlaybackSession.Position = TimeSpan.Zero;
    }

    public void SeekTo(TimeSpan position)
    {
        _lastUiPositionEmitUtc = DateTime.MinValue;
        var duration = _player.PlaybackSession.NaturalDuration;
        var maxSeconds = duration > TimeSpan.Zero ? duration.TotalSeconds : 10000;
        var clampedPosition = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, maxSeconds));

        _player.PlaybackSession.Position = clampedPosition;
        UpdateSmtcTimeline(clampedPosition, duration, force: true);
        Log($"SeekTo: {clampedPosition}");
    }

    private void CleanupTempFile()
    {
        // Maže POUZE přechodné stahovací soubory (.tmp), NIKDY ne trvalou cache (.aac/.webm)
        if (!string.IsNullOrEmpty(_currentTempFile) && File.Exists(_currentTempFile) && _currentTempFile.Contains(".tmp"))
        {
            try { File.Delete(_currentTempFile); } catch { }
        }
        _currentTempFile = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        try
        {
            _thumbnailCts?.Cancel();
            _thumbnailCts?.Dispose();
            _currentThumbnailStream?.Dispose();
            _smtc.ButtonPressed -= OnSmtcButtonPressed;
            _smtc.PlaybackPositionChangeRequested -= OnSmtcPositionChangeRequested;
            _smtc.ShuffleEnabledChangeRequested -= OnSmtcShuffleChangeRequested;
            _smtc.AutoRepeatModeChangeRequested -= OnSmtcRepeatChangeRequested;
            _smtc.DisplayUpdater.ClearAll();
            _smtc.IsEnabled = false;
        }
        catch { }
        _player.PlaybackSession.PositionChanged -= OnPositionChanged;
        _player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
        _player.MediaEnded -= OnMediaEnded;
        _player.MediaFailed -= OnMediaFailed;
        _player.Dispose();
        CleanupTempFile();
    }
}
