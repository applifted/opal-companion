using Jellyfin.Data;
using MediaBrowser.Controller.TV;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Chroma.Plugin;

[ApiController, Authorize, Route("Chroma")]
public sealed class ChromaController(
    IUserManager users,
    ILibraryManager library,
    IDtoService dto,
    ITVSeriesManager tv,
    IUserViewManager views,
    ChangeJournal journal,
    TrailerStreamService trailers) : ControllerBase
{
    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
    private static readonly BaseItemKind[] TrailerParentKinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season];
    private static DtoOptions Options => new()
    {
        Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
            ItemFields.People, ItemFields.MediaSources, ItemFields.MediaStreams, ItemFields.ProductionLocations, ItemFields.Studios],
        EnableUserData = true,
    };

    // Never accept a user ID from the caller, including administrator/API-key callers.
    private User? CurrentUser => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
        ? users.GetUserById(id) : null;

    [HttpGet("Capabilities")]
    public IActionResult Capabilities() =>
        CurrentUser is null
            ? Unauthorized()
            : Ok(new { Version = 1, Home = true, Changes = true, Trailers = trailers.IsAvailable });

    [HttpGet("Home")]
    public IActionResult Home([FromQuery] int limit = 24)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        limit = Math.Clamp(limit, 1, 50);
        var options = new DtoOptions { Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated], EnableUserData = true };
        var excluded = user.GetPreferenceValues<Guid>(PreferenceKind.LatestItemExcludes);
        var ancestors = excluded.Length == 0 ? Array.Empty<Guid>() : library.GetUserRootFolder().GetChildren(user, true)
            .Where(item => item is Folder && !excluded.Contains(item.Id)).Select(item => item.Id).ToArray();
        var resume = library.GetItemsResult(new InternalItemsQuery(user)
        {
            Recursive = true,
            IsResumable = true,
            IncludeItemTypes = Kinds,
            MediaTypes = [MediaType.Video],
            AncestorIds = ancestors,
            Limit = limit,
            IsVirtualItem = false,
            DtoOptions = options,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            EnableTotalRecordCount = false,
        });
        var next = tv.GetNextUp(new NextUpQuery
        {
            User = user,
            Limit = limit,
            EnableTotalRecordCount = false,
            EnableResumable = true,
        }, options);
        BaseItemDto[] Latest(BaseItemKind[] kinds) => views.GetLatestItems(new LatestItemsQuery
        {
            User = user,
            IncludeItemTypes = kinds,
            Limit = limit,
            GroupItems = true,
            IsPlayed = user.HidePlayedInLatest ? false : null,
        }, options)
            .Select(group => dto.GetBaseItemDto(group.Item1 is not null && group.Item2.Count > 1 ? group.Item1 : group.Item2[0], options, user)).ToArray();
        return Ok(new
        {
            ContinueWatching = dto.GetBaseItemDtos(resume.Items, options, user),
            NextUp = dto.GetBaseItemDtos(next.Items, options, user),
            LatestMovies = Latest([BaseItemKind.Movie]),
            LatestShows = Latest([BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode]),
        });
    }

    [HttpGet("Changes")]
    public IActionResult Changes([FromQuery] string? cursor = null, [FromQuery] int limit = 200)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        // Includes library, rating, tags, unrated and schedule restrictions. Folder events also expire cursors.
        var policy = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(users.GetUserDto(user).Policy))));
        try
        {
            var batch = journal.Read(user.Id, policy, cursor, limit);
            var items = batch.Ids.Length == 0 ? [] : library.GetUserRootFolder().GetItems(new InternalItemsQuery(user)
            {
                Recursive = true,
                ItemIds = batch.Ids,
                IncludeItemTypes = Kinds,
                DtoOptions = Options,
                EnableTotalRecordCount = false,
            }).Items;
            var visible = items.Select(i => i.Id).ToHashSet();
            return Ok(new
            {
                batch.Cursor,
                batch.HasMore,
                ResetRequired = cursor is null,
                Items = dto.GetBaseItemDtos(items, Options, user),
                RemovedIds = batch.Ids.Where(id => !visible.Contains(id)).Select(id => id.ToString("N")).ToArray(),
            });
        }
        catch (CursorExpiredException) { return StatusCode(410); }
    }

    /// <summary>
    /// Streams a remote trailer belonging to an authorised Movie, Series or Season item.
    /// Serves cached files with HTTP Range support; on cache miss, streams fragmented MP4 while caching.
    /// </summary>
    [AcceptVerbs("GET", "HEAD"), Route("Trailers/{itemId:guid}/Stream")]
    public async Task<IActionResult> StreamTrailer(Guid itemId, [FromQuery] int index = 0, CancellationToken cancellationToken = default)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (!trailers.IsAvailable) return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var trailerUrl = ResolveAuthorisedTrailerUrl(user, itemId, index);
        if (trailerUrl is null) return NotFound();

        if (trailers.TryGetCachedFile(trailerUrl, out var cachedPath))
        {
            return PhysicalFile(cachedPath, "video/mp4", enableRangeProcessing: true);
        }

        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = "video/mp4";
            Response.Headers.CacheControl = "private, max-age=3600";
            Response.Headers.AcceptRanges = "none";
            return Ok();
        }

        try
        {
            HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = "video/mp4";
            Response.Headers.CacheControl = "private, max-age=3600";
            Response.Headers.AcceptRanges = "none";
            Response.Headers["X-Accel-Buffering"] = "no";
            await trailers.StreamAsync(trailerUrl, Response.Body, cancellationToken).ConfigureAwait(false);
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (TrailerUnavailableException)
        {
            return Response.HasStarted ? new EmptyResult() : StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (TrailerNotFoundException)
        {
            return Response.HasStarted ? new EmptyResult() : NotFound();
        }
        catch (Exception)
        {
            return Response.HasStarted ? new EmptyResult() : StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Optionally pre-warms a remote trailer into the server's bounded disk cache when a title page opens.
    /// Pass wait=true right before starting playback to also receive the resolved duration for cold progressive streams.
    /// </summary>
    [HttpPost("Trailers/{itemId:guid}/Prewarm")]
    public async Task<IActionResult> PrewarmTrailer(
        Guid itemId,
        [FromQuery] int index = 0,
        [FromQuery] bool wait = false,
        CancellationToken cancellationToken = default)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (!trailers.IsAvailable) return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var trailerUrl = ResolveAuthorisedTrailerUrl(user, itemId, index);
        if (trailerUrl is null) return NotFound();

        if (wait)
        {
            try
            {
                var (isCached, durationSeconds) = await trailers.PrepareAsync(trailerUrl, cancellationToken).ConfigureAwait(false);
                return isCached
                    ? Ok(new { Cached = true, DurationSeconds = durationSeconds })
                    : Accepted(new { Cached = false, DurationSeconds = durationSeconds });
            }
            catch (TrailerUnavailableException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            catch (TrailerNotFoundException)
            {
                return NotFound();
            }
            catch (Exception)
            {
                return StatusCode(StatusCodes.Status502BadGateway);
            }
        }

        var cached = trailers.TryStartPrewarm(trailerUrl);
        return cached ? Ok(new { Cached = true }) : Accepted(new { Cached = false });
    }

    private string? ResolveAuthorisedTrailerUrl(User user, Guid itemId, int index)
    {
        if (index < 0 || itemId == Guid.Empty) return null;
        var items = library.GetUserRootFolder().GetItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            ItemIds = [itemId],
            IncludeItemTypes = TrailerParentKinds,
            EnableTotalRecordCount = false,
        }).Items;
        var item = items.FirstOrDefault(i => i.Id == itemId);
        if (item?.RemoteTrailers is null || index >= item.RemoteTrailers.Count) return null;
        var rawUrl = item.RemoteTrailers[index]?.Url;
        return TrailerCacheStore.TryCanonicalizeUrl(rawUrl, out var canonical) ? canonical : null;
    }
}
