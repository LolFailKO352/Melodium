using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Melodium.Models;

namespace Melodium.Models;

public enum RecapPeriod
{
    Week,
    Month,
    Year,
    AllTime
}

public class ListeningEventRecord
{
    public string VideoId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? ArtistId { get; set; }
    public string? ThumbnailUrl { get; set; }
    public double ListenedSeconds { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
}

public class RecapArtistStat
{
    public int Rank { get; set; }
    public string RankText => $"#{Rank}";
    public string Name { get; set; } = string.Empty;
    public string? ArtistId { get; set; }
    public string? ThumbnailUrl { get; set; }
    public int Minutes { get; set; }
    public int PlayCount { get; set; }
    public string Subtitle => $"{Minutes} min • {PlayCount}× přehrání";

    public ArtistModel ToArtistModel() => new()
    {
        Id = ArtistId ?? string.Empty,
        Name = Name,
        ThumbnailUrl = ThumbnailUrl
    };
}

public class RecapSongStat
{
    public int Rank { get; set; }
    public string RankText => $"#{Rank}";
    public SongModel Song { get; set; } = new();
    public int Minutes { get; set; }
    public int PlayCount { get; set; }
    public string Subtitle => $"{Song.Artist} • {Minutes} min ({PlayCount}×)";
}

public class RecapSummaryModel
{
    public RecapPeriod Period { get; set; } = RecapPeriod.Month;
    public string PeriodLabel { get; set; } = "Posledních 30 dní";
    public int TotalMinutes { get; set; }
    public string FormattedTotalTime { get; set; } = "0 min";
    public int TotalPlays { get; set; }
    public int UniqueSongsCount { get; set; }
    public int UniqueArtistsCount { get; set; }
    public int CurrentDayStreak { get; set; }
    public string PeakHourText { get; set; } = "—";
    public bool HasData => TotalPlays > 0 || TotalMinutes > 0;
    public List<RecapArtistStat> TopArtists { get; set; } = new();
    public List<RecapSongStat> TopSongs { get; set; } = new();
}

