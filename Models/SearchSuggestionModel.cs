namespace Melodium.Models;

public enum SearchSuggestionKind
{
    Query,
    History,
    Song,
    Artist,
    Album,
    Playlist
}

public class SearchSuggestionModel
{
    public SearchSuggestionKind Kind { get; set; } = SearchSuggestionKind.Query;
    public string QueryText { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string? ThumbnailUrl { get; set; }

    public SongModel? Song { get; set; }
    public ArtistModel? Artist { get; set; }
    public AlbumModel? Album { get; set; }
    public PlaylistModel? Playlist { get; set; }

    public bool HasThumbnail => !string.IsNullOrWhiteSpace(ThumbnailUrl);
    public bool ShowGlyphIcon => !HasThumbnail;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    public string IconGlyph => Kind switch
    {
        SearchSuggestionKind.History => "\uE81C",
        SearchSuggestionKind.Song => "\uE8D6",
        SearchSuggestionKind.Artist => "\uE77B",
        SearchSuggestionKind.Album => "\uE93C",
        SearchSuggestionKind.Playlist => "\uE8FD",
        _ => "\uE721"
    };

    public override string ToString() => QueryText;
}

