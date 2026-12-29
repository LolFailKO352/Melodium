using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Melodium.Models;

namespace Melodium.Services;

/// <summary>
/// Odesílá autentizovanou YouTube Music playback/watchtime telemetrii
/// (/youtubei/v1/player -> videostatsPlaybackUrl &amp; videostatsWatchtimeUrl).
/// Díky tomu se přehrávání z Melodia (včetně lokální diskové cache i Repeat One)
/// reálně započítává do Google historie, "Poslechnout znovu", Continuity i oficiálního YouTube Music Recapu.
/// </summary>
public class PlaybackTelemetryService
{
    private const string CpnAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_";

    private sealed class TrackingSession
    {
        public string VideoId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Cpn { get; init; } = string.Empty;
        public string? PlaybackUrl { get; set; }
        public string? WatchtimeUrl { get; set; }
        public double DurationSeconds { get; set; }
        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
        public double SegmentStartSec { get; set; }
        public double LastMediaSec { get; set; }
        public bool IsPlaying { get; set; } = true;
        public bool PlaybackPingSent { get; set; }
        public DateTime LastWatchtimeSentUtc { get; set; } = DateTime.UtcNow;
        public int WatchtimePingCount { get; set; }
        public bool IsFinalized { get; set; }
        public Task? InitTask { get; set; }
    }

    private readonly MelodiumService _ytService;
    private readonly object _lock = new();
    private TrackingSession? _session;
    private int _volumePercent = 50;
    private int _successfulPingsCount;

    public bool IsEnabled { get; set; } = true;
    public int SuccessfulPingsCount => _successfulPingsCount;
    public event Action<int>? TelemetryPingSent;

    public PlaybackTelemetryService(MelodiumService ytService)
    {
        _ytService = ytService;
    }

    public void SetVolume(double normalizedVolume)
    {
        _volumePercent = (int)Math.Clamp(Math.Round(normalizedVolume * 100.0), 0, 100);
    }

    /// <summary>
    /// Zahájí novou unikátní telemetrickou relaci s čerstvým CPN pro právě spuštěnou skladbu.
    /// Nejprve korektně uzavře předchozí skladbu (final=1).
    /// </summary>
    public void StartTrackSession(SongModel song, double initialPositionSeconds = 0, double knownDurationSeconds = 0)
    {
        if (song == null || string.IsNullOrWhiteSpace(song.VideoId)) return;

        TrackingSession? previous;
        TrackingSession next;

        lock (_lock)
        {
            previous = _session;
            if (!IsEnabled || !_ytService.HasAuthCookies)
            {
                _session = null;
                next = null!;
            }
            else
            {
                next = new TrackingSession
                {
                    VideoId = song.VideoId,
                    Title = song.Title,
                    Cpn = GenerateCpn(),
                    DurationSeconds = knownDurationSeconds > 0 ? knownDurationSeconds : DiscordRpcService.ParseDurationToSeconds(song.Duration),
                    StartedUtc = DateTime.UtcNow,
                    SegmentStartSec = Math.Max(0, initialPositionSeconds),
                    LastMediaSec = Math.Max(0, initialPositionSeconds),
                    IsPlaying = true,
                    LastWatchtimeSentUtc = DateTime.UtcNow
                };
                _session = next;
            }
        }

        if (previous != null && !previous.IsFinalized)
        {
            _ = FlushSessionAsync(previous, previous.LastMediaSec, state: "paused", isFinal: true);
        }

        if (next != null)
        {
            next.InitTask = InitializeSessionAndSendPlaybackPingAsync(next);
        }
    }

    private async Task InitializeSessionAndSendPlaybackPingAsync(TrackingSession session)
    {
        try
        {
            var tracking = await _ytService.GetPlaybackTrackingUrlsAsync(session.VideoId, session.Cpn);
            if (tracking == null)
            {
                Log($"[Telemetry] Nepodařilo se získat tracking URL pro {session.VideoId}");
                return;
            }

            session.PlaybackUrl = tracking.Value.PlaybackUrl;
            session.WatchtimeUrl = tracking.Value.WatchtimeUrl;
            if (tracking.Value.LengthSeconds > 0)
            {
                session.DurationSeconds = tracking.Value.LengthSeconds;
            }

            if (!string.IsNullOrWhiteSpace(session.PlaybackUrl) && !session.PlaybackPingSent)
            {
                session.PlaybackPingSent = true;
                double rt = Math.Max(0.1, (DateTime.UtcNow - session.StartedUtc).TotalSeconds);
                string url = AppendQuery(session.PlaybackUrl,
                    $"cpn={Uri.EscapeDataString(session.Cpn)}" +
                    $"&ver=2" +
                    $"&c=WEB_REMIX" +
                    $"&cver={Uri.EscapeDataString(_ytService.GetClientVersion())}" +
                    $"&fmt=140" +
                    $"&fs=0" +
                    $"&rt={FormatSec(rt)}" +
                    $"&cmt={FormatSec(session.LastMediaSec)}" +
                    $"&muted={(_volumePercent == 0 ? 1 : 0)}" +
                    $"&volume={_volumePercent}" +
                    $"&hl=cs&gl=CZ");

                bool ok = await _ytService.SendAuthenticatedGetAsync(url);
                Log($"[Telemetry] playback ping ({session.Title} / {session.VideoId}, cpn={session.Cpn}) -> {(ok ? "OK" : "FAIL")}");
                if (ok)
                {
                    int count = Interlocked.Increment(ref _successfulPingsCount);
                    TelemetryPingSent?.Invoke(count);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[Telemetry] Chyba inicializace relace {session.VideoId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Voláno z OnAudioPositionChanged — odesílá watchtime heartbeaty po 10 s, 30 s a dále každých 40 s.
    /// </summary>
    public void OnPositionTick(double currentPositionSeconds, double durationSeconds, bool isPlaying)
    {
        if (!IsEnabled) return;

        TrackingSession? sessionToFlush = null;
        double flushEt = 0;

        lock (_lock)
        {
            if (_session == null || _session.IsFinalized) return;

            if (durationSeconds > 0)
            {
                _session.DurationSeconds = durationSeconds;
            }

            // Detekce většího skoku (seek) -> zapsat předchozí souvislý úsek a začít nový
            if (Math.Abs(currentPositionSeconds - _session.LastMediaSec) > 3.5)
            {
                double oldEnd = _session.LastMediaSec;
                if (oldEnd > _session.SegmentStartSec + 1.0)
                {
                    var captured = _session;
                    double st = captured.SegmentStartSec;
                    captured.SegmentStartSec = currentPositionSeconds;
                    captured.LastMediaSec = currentPositionSeconds;
                    _ = SendWatchtimeSegmentAsync(captured, st, oldEnd, currentPositionSeconds, isPlaying ? "playing" : "paused", isFinal: false);
                    return;
                }
                _session.SegmentStartSec = currentPositionSeconds;
            }

            _session.LastMediaSec = currentPositionSeconds;
            _session.IsPlaying = isPlaying;

            if (!isPlaying) return;

            double sinceLastSec = (DateTime.UtcNow - _session.LastWatchtimeSentUtc).TotalSeconds;
            double thresholdSec = _session.WatchtimePingCount switch
            {
                0 => 10.0, // 1. heartbeat po 10 s (rychlý zápis pozice pro Continuity)
                1 => 20.0, // 2. heartbeat na ~30 s (překročení YouTube 30s prahu pro započtení poslechu)
                _ => 40.0  // další heartbeaty každých 40 s přesně jako webový přehrávač
            };

            if (sinceLastSec >= thresholdSec && currentPositionSeconds > _session.SegmentStartSec + 1.0)
            {
                _session.LastWatchtimeSentUtc = DateTime.UtcNow;
                _session.WatchtimePingCount++;
                sessionToFlush = _session;
                flushEt = currentPositionSeconds;
            }
        }

        if (sessionToFlush != null)
        {
            _ = FlushSessionAsync(sessionToFlush, flushEt, state: "playing", isFinal: false);
        }
    }

    public void OnPaused(double currentPositionSeconds)
    {
        if (!IsEnabled) return;
        TrackingSession? session;
        lock (_lock)
        {
            if (_session == null || _session.IsFinalized) return;
            _session.IsPlaying = false;
            _session.LastMediaSec = currentPositionSeconds;
            session = _session;
        }
        _ = FlushSessionAsync(session, currentPositionSeconds, state: "paused", isFinal: false);
    }

    public void OnResumed(double currentPositionSeconds)
    {
        lock (_lock)
        {
            if (_session == null || _session.IsFinalized) return;
            _session.IsPlaying = true;
            _session.SegmentStartSec = Math.Max(0, currentPositionSeconds);
            _session.LastMediaSec = Math.Max(0, currentPositionSeconds);
            _session.LastWatchtimeSentUtc = DateTime.UtcNow;
        }
    }

    public void OnSeeked(double oldPositionSeconds, double newPositionSeconds)
    {
        if (!IsEnabled) return;
        TrackingSession? session = null;
        double st = 0;
        bool shouldFlush = false;

        lock (_lock)
        {
            if (_session == null || _session.IsFinalized) return;
            if (oldPositionSeconds > _session.SegmentStartSec + 1.0)
            {
                session = _session;
                st = _session.SegmentStartSec;
                shouldFlush = true;
            }
            _session.SegmentStartSec = Math.Max(0, newPositionSeconds);
            _session.LastMediaSec = Math.Max(0, newPositionSeconds);
            _session.LastWatchtimeSentUtc = DateTime.UtcNow;
        }

        if (shouldFlush && session != null)
        {
            _ = SendWatchtimeSegmentAsync(session, st, oldPositionSeconds, newPositionSeconds, session.IsPlaying ? "playing" : "paused", isFinal: false);
        }
    }

    public void OnTrackEnded(SongModel? song, double finalPositionSeconds, bool willRepeatSameTrack)
    {
        TrackingSession? ending;
        lock (_lock)
        {
            ending = _session;
            _session = null;
        }

        if (ending != null && !ending.IsFinalized)
        {
            double endPos = finalPositionSeconds > 0 ? finalPositionSeconds : Math.Max(ending.LastMediaSec, ending.DurationSeconds);
            _ = FlushSessionAsync(ending, endPos, state: "paused", isFinal: true);
        }

        // Při Repeat One musíme založit zcela nové CPN, aby YouTube započítal i opakovaná přehrání do Recapu!
        if (willRepeatSameTrack && song != null)
        {
            StartTrackSession(song, initialPositionSeconds: 0, knownDurationSeconds: ending?.DurationSeconds ?? 0);
        }
    }

    public void FlushOnAppExit()
    {
        TrackingSession? current;
        lock (_lock)
        {
            current = _session;
            _session = null;
        }

        if (current != null && !current.IsFinalized)
        {
            try
            {
                FlushSessionAsync(current, current.LastMediaSec, state: "paused", isFinal: true).Wait(600);
            }
            catch { }
        }
    }

    private async Task FlushSessionAsync(TrackingSession session, double endMediaSec, string state, bool isFinal)
    {
        double st;
        lock (_lock)
        {
            if (session.IsFinalized) return;
            st = session.SegmentStartSec;
            if (endMediaSec < st) endMediaSec = st;
            session.SegmentStartSec = endMediaSec;
            session.LastMediaSec = endMediaSec;
            if (isFinal) session.IsFinalized = true;
        }

        await SendWatchtimeSegmentAsync(session, st, endMediaSec, endMediaSec, state, isFinal);
    }

    private async Task SendWatchtimeSegmentAsync(TrackingSession session, double st, double et, double cmt, string state, bool isFinal)
    {
        try
        {
            if (session.InitTask != null && !session.InitTask.IsCompleted)
            {
                await Task.WhenAny(session.InitTask, Task.Delay(3000));
            }

            if (string.IsNullOrWhiteSpace(session.WatchtimeUrl)) return;
            if (!isFinal && (et - st) < 0.8) return;

            double rt = Math.Max(0.1, (DateTime.UtcNow - session.StartedUtc).TotalSeconds);
            double len = session.DurationSeconds > 0 ? session.DurationSeconds : Math.Max(et, cmt);

            string qs =
                $"cpn={Uri.EscapeDataString(session.Cpn)}" +
                $"&ver=2" +
                $"&c=WEB_REMIX" +
                $"&cver={Uri.EscapeDataString(_ytService.GetClientVersion())}" +
                $"&fmt=140" +
                $"&st={FormatSec(st)}" +
                $"&et={FormatSec(et)}" +
                $"&cmt={FormatSec(cmt)}" +
                $"&rt={FormatSec(rt)}" +
                $"&len={FormatSec(len)}" +
                $"&state={state}" +
                $"&muted={(_volumePercent == 0 ? 1 : 0)}" +
                $"&volume={_volumePercent}" +
                $"&hl=cs&gl=CZ" +
                (isFinal ? "&final=1" : "");

            string url = AppendQuery(session.WatchtimeUrl, qs);
            bool ok = await _ytService.SendAuthenticatedGetAsync(url);
            Log($"[Telemetry] watchtime ({session.Title}, st={FormatSec(st)}, et={FormatSec(et)}, cmt={FormatSec(cmt)}, state={state}, final={(isFinal ? 1 : 0)}) -> {(ok ? "OK" : "FAIL")}");

            if (ok)
            {
                int count = Interlocked.Increment(ref _successfulPingsCount);
                TelemetryPingSent?.Invoke(count);
            }
        }
        catch (Exception ex)
        {
            Log($"[Telemetry] Chyba watchtime pingu: {ex.Message}");
        }
    }

    private static string AppendQuery(string baseUrl, string query)
    {
        return baseUrl.Contains('?', StringComparison.Ordinal)
            ? $"{baseUrl}&{query}"
            : $"{baseUrl}?{query}";
    }

    private static string FormatSec(double seconds)
    {
        return Math.Max(0, seconds).ToString("0.000", CultureInfo.InvariantCulture);
    }

    public static string GenerateCpn()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        Span<char> chars = stackalloc char[16];
        for (int i = 0; i < 16; i++)
        {
            chars[i] = CpnAlphabet[bytes[i] & 63];
        }
        return new string(chars);
    }

    private static void Log(string message)
    {
        System.Diagnostics.Debug.WriteLine(message);
#if DEBUG
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ytm_telemetry_log.txt");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
        }
        catch { }
#endif
    }
}

