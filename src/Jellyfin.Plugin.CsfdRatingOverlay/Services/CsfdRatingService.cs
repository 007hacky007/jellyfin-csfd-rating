using System.Globalization;
using Jellyfin.Plugin.CsfdRatingOverlay.Cache;
using Jellyfin.Plugin.CsfdRatingOverlay.Client;
using Jellyfin.Plugin.CsfdRatingOverlay.Matching;
using Jellyfin.Plugin.CsfdRatingOverlay.Models;
using Jellyfin.Plugin.CsfdRatingOverlay.Queue;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CsfdRatingOverlay.Services;

public class CsfdRatingService
{
    private readonly ILibraryManager _libraryManager;
    private readonly ICsfdCacheStore _cacheStore;
    private readonly CsfdFetchQueue _queue;
    private readonly CsfdClient _csfdClient;
    private readonly ILogger<CsfdRatingService> _logger;

    private OverlayInjectionStatus _injectionStatus = OverlayInjectionStatus.NotAttempted;
    private string? _injectionMessage;

    public CsfdRatingService(
        ILibraryManager libraryManager,
        ICsfdCacheStore cacheStore,
        CsfdFetchQueue queue,
        CsfdClient csfdClient,
        ILogger<CsfdRatingService> logger)
    {
        _libraryManager = libraryManager;
        _cacheStore = cacheStore;
        _queue = queue;
        _csfdClient = csfdClient;
        _logger = logger;
    }

    public async Task<CsfdRatingData> GetAsync(string itemId, bool enqueueIfMissing, CancellationToken cancellationToken)
    {
        var normalizedItemId = NormalizeItemId(itemId);
        var entry = await _cacheStore.GetAsync(normalizedItemId, cancellationToken).ConfigureAwait(false);
        if (entry == null)
        {
            if (enqueueIfMissing)
            {
                Enqueue(normalizedItemId, false, null);
            }

            return new CsfdRatingData
            {
                ItemId = normalizedItemId,
                Status = CsfdCacheEntryStatus.Unknown
            };
        }

        return Map(entry);
    }

    public async Task<IReadOnlyDictionary<string, CsfdRatingData>> GetBatchAsync(IEnumerable<string> itemIds, bool enqueueIfMissing, CancellationToken cancellationToken)
    {
        var list = itemIds.ToArray();
        var normalizedIds = list.Select(NormalizeItemId).ToArray();
        var map = await _cacheStore.GetManyAsync(normalizedIds, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, CsfdRatingData>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < list.Length; i++)
        {
            var id = list[i];
            var normalizedId = normalizedIds[i];

            if (map.TryGetValue(normalizedId, out var entry))
            {
                result[id] = Map(entry);
                continue;
            }

            if (enqueueIfMissing)
            {
                Enqueue(normalizedId, false, null);
            }

            result[id] = new CsfdRatingData { ItemId = normalizedId, Status = CsfdCacheEntryStatus.Unknown };
        }

        return result;
    }

    public void Enqueue(string itemId, bool force, string? fingerprint)
    {
        _queue.Enqueue(new CsfdFetchRequest
        {
            ItemId = NormalizeItemId(itemId),
            Force = force,
            Fingerprint = fingerprint,
            Attempt = 0
        });
    }

    public void SetOverlayInjectionStatus(OverlayInjectionStatus status, string? message)
    {
        _injectionStatus = status;
        _injectionMessage = message;
    }

    public async Task<CsfdPluginStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var stats = await _cacheStore.GetStatsAsync(cancellationToken).ConfigureAwait(false);
        var totalItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
            Recursive = true
        }).Count;

        return new CsfdPluginStatus
        {
            QueueSize = _queue.Count,
            IsPaused = _queue.IsPaused,
            TotalLibraryItems = totalItems,
            CacheStats = stats,
            InjectionStatus = _injectionStatus,
            InjectionMessage = _injectionMessage
        };
    }

    public void SetPaused(bool paused)
    {
        _queue.SetPaused(paused);
    }

    public async Task<int> BackfillLibraryAsync(CancellationToken cancellationToken)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
            Recursive = true
        });

        var now = DateTimeOffset.UtcNow;
        var enqueued = 0;
        foreach (var item in items)
        {
            var fingerprint = MetadataFingerprint.Compute(item);
            var itemId = NormalizeItemId(item.Id.ToString());
            var entry = await _cacheStore.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
            if (ShouldQueue(item, entry, fingerprint, now))
            {
                Enqueue(itemId, false, fingerprint);
                enqueued++;
            }
        }

        _logger.LogInformation("Backfill enqueued {Count} items", enqueued);
        return enqueued;
    }

    public async Task<int> RetryNotFoundAsync(CancellationToken cancellationToken)
    {
        var entries = await _cacheStore.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var count = 0;
        foreach (var entry in entries.Where(e => e.Status == CsfdCacheEntryStatus.NotFound))
        {
            Enqueue(entry.ItemId, true, entry.Fingerprint);
            count++;
        }

        _logger.LogInformation("Retrying {Count} not-found entries", count);
        return count;
    }

    public async Task<int> RetryErrorsAsync(CancellationToken cancellationToken)
    {
        var entries = await _cacheStore.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var count = 0;
        foreach (var entry in entries.Where(e => e.Status == CsfdCacheEntryStatus.ErrorTransient || e.Status == CsfdCacheEntryStatus.ErrorPermanent))
        {
            Enqueue(entry.ItemId, true, entry.Fingerprint);
            count++;
        }

        _logger.LogInformation("Retrying {Count} error entries", count);
        return count;
    }

    public async Task<int> RetryNoRatingAsync(CancellationToken cancellationToken)
    {
        var entries = await _cacheStore.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var count = 0;
        foreach (var entry in entries.Where(e => e.Status == CsfdCacheEntryStatus.ResolvedNoRating))
        {
            Enqueue(entry.ItemId, true, entry.Fingerprint);
            count++;
        }

        _logger.LogInformation("Retrying {Count} no-rating entries", count);
        return count;
    }

    public Task ClearCacheAsync(CancellationToken cancellationToken)
    {
        return _cacheStore.ClearAllAsync(cancellationToken);
    }

    public async Task<CacheEntryDetails?> FindCacheEntryAsync(string term, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return null;
        }

        var normalizedTerm = term.Trim();

        if (Guid.TryParse(normalizedTerm, out var guid))
        {
            var entry = await _cacheStore.GetAsync(NormalizeItemId(guid.ToString()), cancellationToken).ConfigureAwait(false);
            if (entry != null)
            {
                return CreateDetails(new[] { entry });
            }
        }

        var normalizedNoDashes = normalizedTerm.Replace("-", string.Empty, StringComparison.Ordinal);
        var allEntries = await _cacheStore.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var byItemId = allEntries.FirstOrDefault(e => string.Equals(
            e.ItemId.Replace("-", string.Empty, StringComparison.Ordinal),
            normalizedNoDashes,
            StringComparison.OrdinalIgnoreCase));
        if (byItemId != null)
        {
            return CreateDetails(new[] { byItemId });
        }

        var byCsfdId = allEntries
            .Where(e => string.Equals(e.CsfdId, normalizedTerm, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.ItemId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return byCsfdId.Count == 0 ? null : CreateDetails(byCsfdId);
    }

    private CacheEntryDetails CreateDetails(IReadOnlyList<CsfdCacheEntry> entries)
    {
        var matches = entries.Select(e =>
        {
            var (title, year) = TryGetLibraryInfo(e.ItemId);
            return new CacheEntryMatch { ItemId = e.ItemId, LibraryTitle = title, LibraryYear = year };
        }).ToList();

        return new CacheEntryDetails
        {
            Entry = entries[0],
            LibraryTitle = matches[0].LibraryTitle,
            LibraryYear = matches[0].LibraryYear,
            Matches = matches
        };
    }

    public Task<IReadOnlyList<ReviewItem>> GetUnmatchedItemsAsync(CancellationToken cancellationToken)
    {
        return GetReviewItemsAsync(
            new[]
            {
                CsfdCacheEntryStatus.NotFound,
                CsfdCacheEntryStatus.ErrorTransient,
                CsfdCacheEntryStatus.ErrorPermanent
            },
            includeUncached: true,
            cancellationToken);
    }

    public async Task<IReadOnlyList<ReviewItem>> GetReviewItemsAsync(
        IEnumerable<CsfdCacheEntryStatus> statuses,
        bool includeUncached,
        CancellationToken cancellationToken)
    {
        var entries = await _cacheStore.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var cacheMap = entries.ToDictionary(e => e.ItemId, StringComparer.OrdinalIgnoreCase);
        var allowedStatuses = new HashSet<CsfdCacheEntryStatus>(statuses);

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
            Recursive = true
        });

        var result = new List<ReviewItem>();

        foreach (var item in items)
        {
            var itemId = item.Id.ToString();

            if (cacheMap.TryGetValue(itemId, out var entry))
            {
                if (!allowedStatuses.Contains(entry.Status))
                {
                    continue;
                }

                result.Add(new ReviewItem
                {
                    ItemId = itemId,
                    Title = item.Name,
                    OriginalTitle = item.OriginalTitle,
                    Year = item.ProductionYear,
                    Status = entry.Status.ToString(),
                    LastError = entry.LastError,
                    CsfdId = entry.CsfdId,
                    MatchedTitle = entry.MatchedTitle,
                    MatchedYear = entry.MatchedYear,
                    QueryUsed = entry.QueryUsed
                });
            }
            else if (includeUncached)
            {
                result.Add(new ReviewItem
                {
                    ItemId = itemId,
                    Title = item.Name,
                    OriginalTitle = item.OriginalTitle,
                    Year = item.ProductionYear,
                    Status = "NotProcessed",
                    LastError = null
                });
            }
        }
        
        return result.OrderBy(x => x.Title).ToList();
    }

    public Task<CsfdClientResult<IReadOnlyList<CsfdCandidate>>> SearchCsfdAsync(string query, CancellationToken cancellationToken)
    {
        return _csfdClient.SearchAsync(query, cancellationToken);
    }

    public async Task<CsfdCacheEntry> OverrideCacheEntryAsync(string itemIdOrTerm, string csfdId, string? queryUsed, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(itemIdOrTerm))
        {
            throw new ArgumentException("ItemId or search term is required", nameof(itemIdOrTerm));
        }

        if (string.IsNullOrWhiteSpace(csfdId))
        {
            throw new ArgumentException("CsfdId is required", nameof(csfdId));
        }

        var entryDetails = await FindCacheEntryAsync(itemIdOrTerm, cancellationToken).ConfigureAwait(false);
        var targetItemId = entryDetails?.Entry.ItemId;

        if (targetItemId == null && Guid.TryParse(itemIdOrTerm, out var parsedGuid))
        {
            targetItemId = NormalizeItemId(parsedGuid.ToString());
        }

        if (targetItemId == null)
        {
            throw new InvalidOperationException("Item not found in cache and term is not a valid itemId");
        }

        var percent = await GetOverrideRatingAsync(csfdId, cancellationToken).ConfigureAwait(false);
        var cacheEntry = await ApplyOverrideAsync(targetItemId, entryDetails?.Entry, csfdId, percent, queryUsed, cancellationToken).ConfigureAwait(false);
        InvalidateClientCacheVersion();
        return cacheEntry;
    }

    /// <summary>
    /// Overrides several items with the same ČSFD match. The rating is fetched once.
    /// </summary>
    public async Task<CacheEntryDetails> OverrideCacheEntriesAsync(IReadOnlyList<string> itemIds, string csfdId, string? queryUsed, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(csfdId))
        {
            throw new ArgumentException("CsfdId is required", nameof(csfdId));
        }

        var targets = new List<string>();
        foreach (var itemId in itemIds)
        {
            if (!Guid.TryParse(itemId, out var guid))
            {
                throw new ArgumentException($"'{itemId}' is not a valid itemId", nameof(itemIds));
            }

            targets.Add(NormalizeItemId(guid.ToString()));
        }

        targets = targets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0)
        {
            throw new ArgumentException("At least one itemId is required", nameof(itemIds));
        }

        var percent = await GetOverrideRatingAsync(csfdId, cancellationToken).ConfigureAwait(false);
        var updated = new List<CsfdCacheEntry>();
        foreach (var itemId in targets)
        {
            var entry = await _cacheStore.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
            updated.Add(await ApplyOverrideAsync(itemId, entry, csfdId, percent, queryUsed, cancellationToken).ConfigureAwait(false));
        }

        InvalidateClientCacheVersion();
        return CreateDetails(updated);
    }

    private async Task<int?> GetOverrideRatingAsync(string csfdId, CancellationToken cancellationToken)
    {
        var ratingResult = await _csfdClient.GetRatingPercentAsync(csfdId, cancellationToken).ConfigureAwait(false);
        if (!ratingResult.Success)
        {
            throw new Exception(ratingResult.Error ?? "Failed to fetch rating");
        }

        return ratingResult.Payload;
    }

    private async Task<CsfdCacheEntry> ApplyOverrideAsync(string targetItemId, CsfdCacheEntry? existing, string csfdId, int? percent, string? queryUsed, CancellationToken cancellationToken)
    {
        var hasRating = percent is not null;
        var stars = hasRating ? percent!.Value / 10.0 : (double?)null;
        var display = hasRating ? stars!.Value.ToString("0.0", CultureInfo.InvariantCulture) + " ⭐️" : null;

        BaseItem? libraryItem = null;
        if (Guid.TryParse(targetItemId, out var libraryGuid))
        {
            libraryItem = _libraryManager.GetItemById(libraryGuid);
        }

        var cacheEntry = existing ?? new CsfdCacheEntry
        {
            ItemId = targetItemId,
            CreatedUtc = DateTimeOffset.UtcNow
        };

        cacheEntry.Status = hasRating ? CsfdCacheEntryStatus.Resolved : CsfdCacheEntryStatus.ResolvedNoRating;
        cacheEntry.CsfdId = csfdId;
        cacheEntry.Percent = percent;
        cacheEntry.Stars = stars;
        cacheEntry.DisplayText = display;
        cacheEntry.MatchedTitle = libraryItem?.Name ?? cacheEntry.MatchedTitle;
        cacheEntry.MatchedYear = libraryItem?.ProductionYear ?? cacheEntry.MatchedYear;
        cacheEntry.Fingerprint = libraryItem != null ? MetadataFingerprint.Compute(libraryItem) : cacheEntry.Fingerprint;
        cacheEntry.AttemptedUtc = DateTimeOffset.UtcNow;
        cacheEntry.AttemptCount = existing?.AttemptCount ?? 0;
        cacheEntry.LastError = null;
        cacheEntry.RetryAfterUtc = hasRating ? null : DateTimeOffset.UtcNow + TimeSpan.FromHours(24);
        cacheEntry.QueryUsed = queryUsed ?? cacheEntry.QueryUsed;

        await _cacheStore.UpsertAsync(cacheEntry, cancellationToken).ConfigureAwait(false);
        await PersistLibraryMetadataAsync(libraryItem, cacheEntry, cancellationToken).ConfigureAwait(false);
        return cacheEntry;
    }

    public async Task ManualMatchAsync(string itemId, string csfdId, CancellationToken cancellationToken)
    {
        var ratingResult = await _csfdClient.GetRatingPercentAsync(csfdId, cancellationToken).ConfigureAwait(false);
        if (!ratingResult.Success)
        {
            throw new Exception(ratingResult.Error ?? "Failed to fetch rating");
        }

        var hasRating = ratingResult.Payload is not null;
        var percent = ratingResult.Payload;
        var stars = hasRating ? percent!.Value / 10.0 : (double?)null;
        var display = hasRating ? stars!.Value.ToString("0.0", CultureInfo.InvariantCulture) + " ⭐️" : null;

        string? fingerprint = null;
        string? matchedTitle = null;
        int? matchedYear = null;

        if (Guid.TryParse(itemId, out var guid))
        {
            var item = _libraryManager.GetItemById(guid);
            if (item != null)
            {
                fingerprint = MetadataFingerprint.Compute(item);
                matchedTitle = item.Name;
                matchedYear = item.ProductionYear;
            }
        }

        var normalizedItemId = NormalizeItemId(itemId);

        var entry = new CsfdCacheEntry
        {
            ItemId = normalizedItemId,
            Status = hasRating ? CsfdCacheEntryStatus.Resolved : CsfdCacheEntryStatus.ResolvedNoRating,
            CsfdId = csfdId,
            Percent = percent,
            Stars = stars,
            DisplayText = display,
            MatchedTitle = matchedTitle,
            MatchedYear = matchedYear,
            CreatedUtc = DateTimeOffset.UtcNow,
            AttemptedUtc = DateTimeOffset.UtcNow,
            Fingerprint = fingerprint,
            AttemptCount = 0,
            LastError = null,
            RetryAfterUtc = hasRating ? null : DateTimeOffset.UtcNow + TimeSpan.FromHours(24)
        };

        await _cacheStore.UpsertAsync(entry, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("ManualMatch: cache upserted for {ItemId}, CsfdId={CsfdId}, HasRating={HasRating}", normalizedItemId, csfdId, hasRating);

        if (Guid.TryParse(normalizedItemId, out var normalizedGuid))
        {
            var item = _libraryManager.GetItemById(normalizedGuid);
            _logger.LogDebug("ManualMatch: GetItemById({Guid}) returned {Result}", normalizedGuid, item is null ? "null" : item.Name);
            await PersistLibraryMetadataAsync(item, entry, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _logger.LogWarning("ManualMatch: could not parse normalizedItemId={ItemId} as GUID, skipping metadata persist", normalizedItemId);
        }

        InvalidateClientCacheVersion();
    }

    private bool ShouldQueue(BaseItem item, CsfdCacheEntry? entry, string fingerprint, DateTimeOffset now)
    {
        if (entry == null)
        {
            return true;
        }

        return entry.Status switch
        {
            CsfdCacheEntryStatus.Resolved => false,
            CsfdCacheEntryStatus.NotFound => !string.Equals(entry.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase),
            CsfdCacheEntryStatus.ErrorPermanent => false,
            CsfdCacheEntryStatus.ErrorTransient => !entry.RetryAfterUtc.HasValue || entry.RetryAfterUtc.Value <= now,
            CsfdCacheEntryStatus.ResolvedNoRating => !entry.RetryAfterUtc.HasValue || entry.RetryAfterUtc.Value <= now,
            _ => true
        };
    }

    private static CsfdRatingData Map(CsfdCacheEntry entry) => new()
    {
        ItemId = entry.ItemId,
        Status = entry.Status,
        Percent = entry.Percent,
        Stars = entry.Stars,
        DisplayText = entry.DisplayText,
        CsfdId = entry.CsfdId
    };

    private static string NormalizeItemId(string itemId)
    {
        if (Guid.TryParse(itemId, out var guid))
        {
            return guid.ToString();
        }

        return itemId;
    }

    private async Task PersistLibraryMetadataAsync(BaseItem? item, CsfdCacheEntry entry, CancellationToken cancellationToken)
    {
        if (item is null)
        {
            _logger.LogWarning("PersistLibraryMetadata: item is null for CsfdId={CsfdId}, skipping", entry.CsfdId);
            return;
        }

        await Providers.CsfdNativeRatingHelper.PersistMetadataAsync(item, entry, _logger, cancellationToken).ConfigureAwait(false);
    }

    private static void InvalidateClientCacheVersion()
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return;
        }

        plugin.Configuration.ClientCacheVersion = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        plugin.UpdateConfiguration(plugin.Configuration);
    }

    private (string? Title, int? Year) TryGetLibraryInfo(string itemId)
    {
        if (!Guid.TryParse(itemId, out var guid))
        {
            return (null, null);
        }

        var item = _libraryManager.GetItemById(guid);
        return item == null ? (null, null) : (item.Name, item.ProductionYear);
    }
}
