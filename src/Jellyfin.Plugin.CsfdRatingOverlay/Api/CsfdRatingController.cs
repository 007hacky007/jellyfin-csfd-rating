using System.IO;
using System.Reflection;
using Jellyfin.Plugin.CsfdRatingOverlay.Cache;
using Jellyfin.Plugin.CsfdRatingOverlay.Models;
using Jellyfin.Plugin.CsfdRatingOverlay.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CsfdRatingOverlay.Api;

[ApiController]
[Authorize]
[Route("Plugins/CsfdRatingOverlay")]
public class CsfdRatingController : ControllerBase
{
    private readonly CsfdRatingService _ratingService;
    private readonly ICsfdCacheStore _cacheStore;

    public CsfdRatingController(CsfdRatingService ratingService, ICsfdCacheStore cacheStore)
    {
        _ratingService = ratingService;
        _cacheStore = cacheStore;
    }

    [AllowAnonymous]
    [HttpGet("csfd/client-config")]
    public IActionResult GetClientConfig()
    {
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        return Ok(new
        {
            clientCacheVersion = config.ClientCacheVersion,
            overlayDetailEnabled = config.OverlayDetailEnabled,
            overlayPosterEnabled = config.OverlayPosterEnabled,
            detailIconStyle = config.DetailIconStyle.ToString()
        });
    }

    [HttpGet("csfd/items/{itemId}")]
    public async Task<IActionResult> GetItem(string itemId, CancellationToken cancellationToken)
    {
        var result = await _ratingService.GetAsync(itemId, enqueueIfMissing: true, cancellationToken);
        if (result.Status == CsfdCacheEntryStatus.Unknown)
        {
            return Accepted(result);
        }

        return Ok(result);
    }

    [HttpPost("csfd/items/batch")]
    public async Task<IActionResult> GetBatch([FromBody] BatchRequest request, CancellationToken cancellationToken)
    {
        if (request?.ItemIds == null || request.ItemIds.Count == 0)
        {
            return BadRequest("itemIds required");
        }

        var result = await _ratingService.GetBatchAsync(request.ItemIds, enqueueIfMissing: true, cancellationToken);
        return Ok(result);
    }

    [HttpGet("csfd/status")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        var status = await _ratingService.GetStatusAsync(cancellationToken);
        return Ok(status);
    }

    [HttpGet("csfd/unmatched")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> GetUnmatched(CancellationToken cancellationToken)
    {
        var items = await _ratingService.GetUnmatchedItemsAsync(cancellationToken);
        return Ok(items);
    }

    [HttpGet("csfd/review")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> GetReview([FromQuery] string statuses, [FromQuery] bool includeUncached = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(statuses))
        {
            return BadRequest("statuses required");
        }

        var parsedStatuses = new List<CsfdCacheEntryStatus>();
        foreach (var rawStatus in statuses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<CsfdCacheEntryStatus>(rawStatus, ignoreCase: true, out var status))
            {
                return BadRequest($"Invalid status: {rawStatus}");
            }

            parsedStatuses.Add(status);
        }

        var items = await _ratingService.GetReviewItemsAsync(parsedStatuses, includeUncached, cancellationToken);
        return Ok(items);
    }

    [HttpGet("csfd/cache/find")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> FindCache([FromQuery] string term, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return BadRequest("term required");
        }

        var entry = await _ratingService.FindCacheEntryAsync(term, cancellationToken);
        if (entry == null)
        {
            return NotFound();
        }

        return Ok(entry);
    }

    [HttpPost("csfd/search")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> Search([FromBody] SearchRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request?.Query))
        {
            return BadRequest("Query required");
        }

        var result = await _ratingService.SearchCsfdAsync(request.Query, cancellationToken);
        if (!result.Success)
        {
            return StatusCode(500, result.Error);
        }

        return Ok(result.Payload);
    }

    [HttpPost("csfd/match")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> Match([FromBody] MatchRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request?.ItemId) || string.IsNullOrWhiteSpace(request?.CsfdId))
        {
            return BadRequest("ItemId and CsfdId required");
        }

        try
        {
            await _ratingService.ManualMatchAsync(request.ItemId, request.CsfdId, cancellationToken);
            return Ok();
        }
        catch (Exception ex)
        {
            return StatusCode(500, ex.Message);
        }
    }

    [HttpPost("csfd/cache/override")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> OverrideCache([FromBody] CacheOverrideRequest request, CancellationToken cancellationToken)
    {
        var several = request?.ItemIds is { Count: > 0 };
        if (request == null || (!several && string.IsNullOrWhiteSpace(request.ItemIdOrTerm)) || string.IsNullOrWhiteSpace(request.CsfdId))
        {
            return BadRequest("ItemIds or ItemIdOrTerm, and CsfdId required");
        }

        try
        {
            if (several)
            {
                return Ok(await _ratingService.OverrideCacheEntriesAsync(request.ItemIds!, request.CsfdId, request.QueryUsed, cancellationToken));
            }

            var entry = await _ratingService.OverrideCacheEntryAsync(request.ItemIdOrTerm, request.CsfdId, request.QueryUsed, cancellationToken);
            var details = await _ratingService.FindCacheEntryAsync(entry.ItemId, cancellationToken);
            return Ok(details ?? new CacheEntryDetails { Entry = entry });
        }
        catch (Exception ex)
        {
            return StatusCode(500, ex.Message);
        }
    }

    [HttpGet("web/overlay.js")]
    [AllowAnonymous]
    public IActionResult GetOverlayScript()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg != null && !cfg.OverlayInjectionEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Overlay injection disabled");
        }

        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = "Jellyfin.Plugin.CsfdRatingOverlay.Web.overlay.js";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        var content = reader.ReadToEnd();
        return Content(content, "application/javascript");
    }

    [HttpGet("web/assets/{assetName}")]
    [AllowAnonymous]
    public IActionResult GetWebAsset(string assetName)
    {
        var resourceName = assetName switch
        {
            "logo-social.png" => "Jellyfin.Plugin.CsfdRatingOverlay.Web.Assets.logo-social.png",
            "logo-white-red-small.png" => "Jellyfin.Plugin.CsfdRatingOverlay.Web.Assets.logo-white-red-small.png",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(resourceName))
        {
            return NotFound();
        }

        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return NotFound();
        }

        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return File(memory.ToArray(), "image/png");
    }

    [HttpPost("csfd/actions/pause")]
    [Authorize(Roles = "Administrator")]
    public IActionResult Pause()
    {
        _ratingService.SetPaused(true);
        return Ok(new { status = "paused" });
    }

    [HttpPost("csfd/actions/resume")]
    [Authorize(Roles = "Administrator")]
    public IActionResult Resume()
    {
        _ratingService.SetPaused(false);
        return Ok(new { status = "resumed" });
    }

    [HttpPost("csfd/actions/backfill")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> Backfill(CancellationToken cancellationToken)
    {
        var count = await _ratingService.BackfillLibraryAsync(cancellationToken);
        return Ok(new { enqueued = count });
    }

    [HttpPost("csfd/actions/retry-notfound")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> RetryNotFound(CancellationToken cancellationToken)
    {
        var count = await _ratingService.RetryNotFoundAsync(cancellationToken);
        return Ok(new { enqueued = count });
    }

    [HttpPost("csfd/actions/retry-errors")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> RetryErrors(CancellationToken cancellationToken)
    {
        var count = await _ratingService.RetryErrorsAsync(cancellationToken);
        return Ok(new { enqueued = count });
    }

    [HttpPost("csfd/actions/retry-norating")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> RetryNoRating(CancellationToken cancellationToken)
    {
        var count = await _ratingService.RetryNoRatingAsync(cancellationToken);
        return Ok(new { enqueued = count });
    }

    [HttpPost("csfd/actions/reset-cache")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> ResetCache(CancellationToken cancellationToken)
    {
        await _cacheStore.ClearAllAsync(cancellationToken);
        return Ok(new { status = "cleared" });
    }
}

public class BatchRequest
{
    public List<string> ItemIds { get; set; } = new();
}
