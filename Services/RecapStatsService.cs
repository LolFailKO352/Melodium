using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Melodium.Models;

namespace Melodium.Services;

/// <summary>
/// Lokální sledování reálně odposlouchaných minut, počtu přehrání, top skladeb a top interpretů.
/// Ukládá data do %LOCALAPPDATA%\Melodium\listening_stats.json a generuje statistiky pro Melodium Recap.
/// </summary>
public class RecapStatsService
{
    private readonly string _statsFilePath;
    private readonly object _lock = new();
    private List<ListeningEventRecord> _events = new();

    // Aktivní měření aktuálně přehrávané skladby
    private SongModel? _activeSong;
    private DateTime _activeStartedUtc;
    private double _activeAccumulatedSeconds;
    private DateTime? _lastTickUtc;
    private bool _activeIsPlaying;
    private bool _activeAlreadySaved;

    public event Action? StatsUpdated;

    public RecapStatsService()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(appData, "Melodium");
        Directory.CreateDirectory(dir);
        _statsFilePath = Path.Combine(dir, "listening_stats.json");
        Load();
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_statsFilePath))
                {
                    var json = File.ReadAllText(_statsFilePath);
                    var loaded = JsonSerializer.Deserialize<List<ListeningEventRecord>>(json);
                    if (loaded != null)
                    {
                        _events = loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RecapStatsService] Chyba při načítání statistik: {ex.Message}");
            }
        }
    }

    private void SaveUnlocked()
    {
        try
        {
            // Udržujeme rozumný strop posledních 25 000 přehrání
            if (_events.Count > 25000)
            {
                _events = _events.Skip(_events.Count - 25000).ToList();
            }
            var json = JsonSerializer.Serialize(_events, new JsonSerializerOptions { WriteIndented = false });
            File.WriteAllText(_statsFilePath, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapStatsService] Chyba při ukládání statistik: {ex.Message}");
        }
    }

    public void StartTrack(SongModel song)
    {
        bool changed = false;
        lock (_lock)
        {
            changed = CommitActiveTrackUnlocked();
            _activeSong = song;
            _activeStartedUtc = DateTime.UtcNow;
            _activeAccumulatedSeconds = 0;
            _lastTickUtc = DateTime.UtcNow;
            _activeIsPlaying = true;
            _activeAlreadySaved = false;
        }

        if (changed)
        {
            try { StatsUpdated?.Invoke(); } catch { }
        }
    }

    public void OnPlaybackStateChanged(bool isPlaying)
    {
        bool changed = false;
        lock (_lock)
        {
            if (_activeSong == null) return;
            var now = DateTime.UtcNow;
            if (_activeIsPlaying && _lastTickUtc.HasValue)
            {
                double delta = (now - _lastTickUtc.Value).TotalSeconds;
                if (delta > 0 && delta < 15)
                {
                    _activeAccumulatedSeconds += delta;
                }
            }
            _activeIsPlaying = isPlaying;
            _lastTickUtc = isPlaying ? now : null;

            // Při pozastavení po alespoň 15 sekundách průběžně uložíme
            if (!isPlaying && _activeAccumulatedSeconds >= 15)
            {
                changed = UpdateOrCommitActiveTrackUnlocked();
            }
        }

        if (changed)
        {
            try { StatsUpdated?.Invoke(); } catch { }
        }
    }

    public void OnPlaybackTick(bool isPlaying)
    {
        lock (_lock)
        {
            if (_activeSong == null) return;
            var now = DateTime.UtcNow;
            if (isPlaying && _activeIsPlaying && _lastTickUtc.HasValue)
            {
                double delta = (now - _lastTickUtc.Value).TotalSeconds;
                if (delta > 0 && delta < 15)
                {
                    _activeAccumulatedSeconds += delta;
                }
                _lastTickUtc = now;
            }
            else if (isPlaying)
            {
                _activeIsPlaying = true;
                _lastTickUtc = now;
            }
            else
            {
                _activeIsPlaying = false;
                _lastTickUtc = null;
            }
        }
    }

    public void CommitCurrentSession()
    {
        bool changed;
        lock (_lock)
        {
            changed = CommitActiveTrackUnlocked();
            _activeSong = null;
            _activeAccumulatedSeconds = 0;
            _lastTickUtc = null;
            _activeIsPlaying = false;
            _activeAlreadySaved = false;
        }

        if (changed)
        {
            try { StatsUpdated?.Invoke(); } catch { }
        }
    }

    private bool UpdateOrCommitActiveTrackUnlocked()
    {
        if (_activeSong == null || string.IsNullOrWhiteSpace(_activeSong.VideoId)) return false;
        if (_activeAccumulatedSeconds < 5) return false;

        if (_activeAlreadySaved && _events.Count > 0 &&
            _events[^1].VideoId == _activeSong.VideoId &&
            _events[^1].StartedAtUtc == _activeStartedUtc)
        {
            _events[^1].ListenedSeconds = Math.Round(_activeAccumulatedSeconds, 1);
        }
        else
        {
            _events.Add(new ListeningEventRecord
            {
                VideoId = _activeSong.VideoId,
                Title = _activeSong.Title,
                Artist = CleanArtistForStats(_activeSong.Artist),
                ArtistId = _activeSong.ArtistId,
                ThumbnailUrl = _activeSong.ThumbnailUrl,
                ListenedSeconds = Math.Round(_activeAccumulatedSeconds, 1),
                StartedAtUtc = _activeStartedUtc
            });
            _activeAlreadySaved = true;
        }

        SaveUnlocked();
        return true;
    }

    private bool CommitActiveTrackUnlocked()
    {
        if (_activeSong == null) return false;
        if (_activeIsPlaying && _lastTickUtc.HasValue)
        {
            double delta = (DateTime.UtcNow - _lastTickUtc.Value).TotalSeconds;
            if (delta > 0 && delta < 15)
            {
                _activeAccumulatedSeconds += delta;
            }
        }
        return UpdateOrCommitActiveTrackUnlocked();
    }

    private static string CleanArtistForStats(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return "Neznámý interpret";
        string cleaned = artist.Trim();
        int bullet = cleaned.IndexOf('•');
        if (bullet > 0)
        {
            cleaned = cleaned.Substring(0, bullet).Trim();
        }
        return string.IsNullOrWhiteSpace(cleaned) ? "Neznámý interpret" : cleaned;
    }

    public RecapSummaryModel ComputeSummary(RecapPeriod period)
    {
        List<ListeningEventRecord> snapshot;
        lock (_lock)
        {
            snapshot = _events.ToList();
            // Zahrnout i rozposlouchanou aktuální skladbu v paměti (aby uživatel viděl živý nárůst minut)
            if (_activeSong != null && _activeAccumulatedSeconds >= 5 && !_activeAlreadySaved)
            {
                snapshot.Add(new ListeningEventRecord
                {
                    VideoId = _activeSong.VideoId,
                    Title = _activeSong.Title,
                    Artist = CleanArtistForStats(_activeSong.Artist),
                    ArtistId = _activeSong.ArtistId,
                    ThumbnailUrl = _activeSong.ThumbnailUrl,
                    ListenedSeconds = _activeAccumulatedSeconds,
                    StartedAtUtc = _activeStartedUtc
                });
            }
        }

        DateTime cutoffUtc = period switch
        {
            RecapPeriod.Week => DateTime.UtcNow.AddDays(-7),
            RecapPeriod.Month => DateTime.UtcNow.AddDays(-30),
            RecapPeriod.Year => DateTime.UtcNow.AddDays(-365),
            _ => DateTime.MinValue
        };

        string label = period switch
        {
            RecapPeriod.Week => "Posledních 7 dní",
            RecapPeriod.Month => "Posledních 30 dní",
            RecapPeriod.Year => "Poslední rok",
            _ => "Celkem od začátku"
        };

        var filtered = snapshot.Where(e => e.StartedAtUtc >= cutoffUtc).ToList();
        double totalSeconds = filtered.Sum(e => e.ListenedSeconds);
        int totalMinutes = (int)Math.Round(totalSeconds / 60.0);

        string formattedTime = totalMinutes >= 60
            ? $"{totalMinutes / 60} h {totalMinutes % 60} min"
            : $"{totalMinutes} min";

        int totalPlays = filtered.Count(e => e.ListenedSeconds >= 10);
        int uniqueSongs = filtered.Select(e => e.VideoId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Count();
        int uniqueArtists = filtered.Select(e => e.Artist).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        // Top interpreti
        var topArtists = filtered
            .Where(e => !string.IsNullOrWhiteSpace(e.Artist) && e.Artist != "Neznámý interpret")
            .GroupBy(e => e.Artist, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Name = g.First().Artist,
                ArtistId = g.Select(x => x.ArtistId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
                ThumbnailUrl = g.Select(x => x.ThumbnailUrl).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)),
                Seconds = g.Sum(x => x.ListenedSeconds),
                Plays = g.Count(x => x.ListenedSeconds >= 10)
            })
            .OrderByDescending(x => x.Seconds)
            .Take(5)
            .Select((x, idx) => new RecapArtistStat
            {
                Rank = idx + 1,
                Name = x.Name,
                ArtistId = x.ArtistId,
                ThumbnailUrl = x.ThumbnailUrl,
                Minutes = Math.Max(1, (int)Math.Round(x.Seconds / 60.0)),
                PlayCount = Math.Max(1, x.Plays)
            })
            .ToList();

        // Top skladby
        var topSongs = filtered
            .Where(e => !string.IsNullOrWhiteSpace(e.VideoId))
            .GroupBy(e => e.VideoId, StringComparer.Ordinal)
            .Select(g =>
            {
                var first = g.OrderByDescending(x => x.StartedAtUtc).First();
                return new
                {
                    Song = new SongModel
                    {
                        VideoId = first.VideoId,
                        Title = first.Title,
                        Artist = first.Artist,
                        ArtistId = g.Select(x => x.ArtistId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
                        ThumbnailUrl = g.Select(x => x.ThumbnailUrl).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u))
                    },
                    Seconds = g.Sum(x => x.ListenedSeconds),
                    Plays = g.Count(x => x.ListenedSeconds >= 10)
                };
            })
            .OrderByDescending(x => x.Seconds)
            .Take(8)
            .Select((x, idx) => new RecapSongStat
            {
                Rank = idx + 1,
                Song = x.Song,
                Minutes = Math.Max(1, (int)Math.Round(x.Seconds / 60.0)),
                PlayCount = Math.Max(1, x.Plays)
            })
            .ToList();

        // Série po sobě jdoucích dnů poslechu (z celé historie)
        int streak = ComputeDayStreak(snapshot);

        // Nejaktivnější hodina dne
        string peakHour = "—";
        if (filtered.Count > 0)
        {
            var topHour = filtered
                .GroupBy(e => e.StartedAtUtc.ToLocalTime().Hour)
                .OrderByDescending(g => g.Sum(x => x.ListenedSeconds))
                .First().Key;
            peakHour = $"{topHour:00}:00 – {(topHour + 1) % 24:00}:00";
        }

        return new RecapSummaryModel
        {
            Period = period,
            PeriodLabel = label,
            TotalMinutes = totalMinutes,
            FormattedTotalTime = formattedTime,
            TotalPlays = totalPlays,
            UniqueSongsCount = uniqueSongs,
            UniqueArtistsCount = uniqueArtists,
            CurrentDayStreak = streak,
            PeakHourText = peakHour,
            TopArtists = topArtists,
            TopSongs = topSongs
        };
    }

    public List<SongModel> GetRecentHistory(int maxItems = 60)
    {
        List<ListeningEventRecord> snapshot;
        lock (_lock)
        {
            snapshot = _events.ToList();
        }

        var result = new List<SongModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var today = DateTime.Now.Date;

        foreach (var ev in snapshot.OrderByDescending(e => e.StartedAtUtc))
        {
            if (string.IsNullOrWhiteSpace(ev.VideoId)) continue;
            if (!seen.Add(ev.VideoId)) continue;

            var localTime = ev.StartedAtUtc.ToLocalTime();
            string dateLabel = localTime.Date == today
                ? $"Dnes • {localTime:HH:mm}"
                : localTime.Date == today.AddDays(-1)
                    ? $"Včera • {localTime:HH:mm}"
                    : $"{localTime:d. M.} • {localTime:HH:mm}";

            result.Add(new SongModel
            {
                VideoId = ev.VideoId,
                Title = string.IsNullOrWhiteSpace(ev.Title) ? "Neznámá skladba" : ev.Title,
                Artist = string.IsNullOrWhiteSpace(ev.Artist) ? "Neznámý interpret" : ev.Artist,
                ArtistId = ev.ArtistId,
                ThumbnailUrl = ev.ThumbnailUrl,
                HistoryGroup = dateLabel,
                SourceBadge = "Melodium"
            });

            if (result.Count >= maxItems) break;
        }

        return result;
    }

    private static int ComputeDayStreak(List<ListeningEventRecord> events)
    {
        var days = events
            .Where(e => e.ListenedSeconds >= 10)
            .Select(e => e.StartedAtUtc.ToLocalTime().Date)
            .Distinct()
            .OrderByDescending(d => d)
            .ToList();

        if (days.Count == 0) return 0;

        var today = DateTime.Now.Date;
        if (days[0] < today.AddDays(-1)) return 0;

        int streak = 1;
        for (int i = 1; i < days.Count; i++)
        {
            if ((days[i - 1] - days[i]).TotalDays == 1)
            {
                streak++;
            }
            else
            {
                break;
            }
        }
        return streak;
    }
}

