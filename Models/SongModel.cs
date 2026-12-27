using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Melodium.Models
{
    public partial class SongModel : ObservableObject
    {
        public string VideoId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string? ArtistId { get; set; }
        public string? ThumbnailUrl { get; set; }
        public string? Duration { get; set; }
        public string? SetVideoId { get; set; }
        public string? HistoryGroup { get; set; }
        public string? SourceBadge { get; set; }

        public bool HasHistoryGroup => !string.IsNullOrWhiteSpace(HistoryGroup);
        public bool HasSourceBadge => !string.IsNullOrWhiteSpace(SourceBadge);

        [ObservableProperty]
        public partial bool CanEdit { get; set; }

        [ObservableProperty]
        public partial bool IsLiked { get; set; }

        [ObservableProperty]
        public partial bool IsCurrent { get; set; }

        [ObservableProperty]
        public partial bool IsCurrentlyPlaying { get; set; }
    }
}

