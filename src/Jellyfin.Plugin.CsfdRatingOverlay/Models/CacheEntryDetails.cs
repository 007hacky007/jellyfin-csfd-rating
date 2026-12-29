using Jellyfin.Plugin.CsfdRatingOverlay.Cache;

namespace Jellyfin.Plugin.CsfdRatingOverlay.Models;

public class CacheEntryDetails
{
    public required CsfdCacheEntry Entry { get; init; }

    public string? LibraryTitle { get; init; }

    public int? LibraryYear { get; init; }

    /// <summary>
    /// Every item the search found, this one included: a ČSFD ID can belong to several copies of a movie.
    /// </summary>
    public IReadOnlyList<CacheEntryMatch> Matches { get; init; } = Array.Empty<CacheEntryMatch>();
}

public class CacheEntryMatch
{
    public required string ItemId { get; init; }

    public string? LibraryTitle { get; init; }

    public int? LibraryYear { get; init; }
}
