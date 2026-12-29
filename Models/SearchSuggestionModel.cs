using System;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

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

    /// <summary>
    /// Bezpečně vrací ImageSource z ThumbnailUrl (pouze HTTP/HTTPS mimo lokální/UNC cesty),
    /// nebo null pokud je URL neplatná. Zabraňuje ArgumentException v XAML bindingu i UNC/file:// úniku.
    /// </summary>
    public ImageSource? ThumbnailImage
    {
        get
        {
            if (!Melodium.Services.SecurityValidators.TryNormalizeSafeHttpImageUrl(ThumbnailUrl, out var safeUri) || safeUri == null)
                return null;
            try
            {
                return new BitmapImage(safeUri);
            }
            catch
            {
                return null;
            }
        }
    }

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

