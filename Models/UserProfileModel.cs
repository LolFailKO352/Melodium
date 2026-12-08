using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Melodium.Models;

public partial class UserProfileModel : ObservableObject
{
    [ObservableProperty]
    public partial string Name { get; set; } = "Můj účet";

    [ObservableProperty]
    public partial string? Handle { get; set; }

    [ObservableProperty]
    public partial string? ChannelId { get; set; }

    [ObservableProperty]
    public partial string? AvatarUrl { get; set; }

    [ObservableProperty]
    public partial string? Email { get; set; }

    [ObservableProperty]
    public partial string? RecapBrowseId { get; set; }

    [ObservableProperty]
    public partial string SessionStatusText { get; set; } = "Přihlášení aktivní";

    [ObservableProperty]
    public partial DateTime? LastSyncedAt { get; set; }

    public ObservableCollection<SongModel> RecentHistory { get; } = new();
    public ObservableCollection<PlaylistModel> UserPlaylists { get; } = new();
    public ObservableCollection<PlaylistModel> RecapPlaylists { get; } = new();
}

