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
using Microsoft.AspNetCore.Mvc;

namespace Opal.Plugin;

[ApiController, Authorize, Route("Opal")]
public sealed class OpalController(IUserManager users, ILibraryManager library, IDtoService dto,
    ITVSeriesManager tv, IUserViewManager views, ChangeJournal journal, PushNotificationService push) : ControllerBase
{
    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
    private static DtoOptions Options => new() { Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
        ItemFields.People, ItemFields.MediaSources, ItemFields.MediaStreams, ItemFields.ProductionLocations, ItemFields.Studios], EnableUserData = true };
    // Never accept a user ID from the caller, including administrator/API-key callers.
    private User? CurrentUser => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
        ? users.GetUserById(id) : null;

    [HttpGet("Capabilities")]
    public IActionResult Capabilities() => CurrentUser is null ? Unauthorized() : Ok(new { Version = 1, Home = true, Changes = true, Push = true });

    // The fields Opal stores for a list item, so Home rows can replace its standard Home requests.
    internal static DtoOptions HomeOptions => new() { Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
        ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds], EnableUserData = true };

    [HttpGet("Home")]
    public IActionResult Home([FromQuery] int limit = 24)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        limit = Math.Clamp(limit, 1, 50);
        var options = HomeOptions;
        var excluded = user.GetPreferenceValues<Guid>(PreferenceKind.LatestItemExcludes);
        var ancestors = excluded.Length == 0 ? Array.Empty<Guid>() : library.GetUserRootFolder().GetChildren(user, true)
            .Where(item => item is Folder && !excluded.Contains(item.Id)).Select(item => item.Id).ToArray();
        var resume = library.GetItemsResult(new InternalItemsQuery(user) { Recursive = true, IsResumable = true,
            IncludeItemTypes = Kinds, MediaTypes = [MediaType.Video], AncestorIds = ancestors,
            Limit = limit, IsVirtualItem = false, DtoOptions = options,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)], EnableTotalRecordCount = false });
        var next = tv.GetNextUp(new NextUpQuery { User = user, Limit = limit, EnableTotalRecordCount = false,
            EnableResumable = true }, options);
        BaseItemDto[] Latest(BaseItemKind[] kinds) => views.GetLatestItems(new LatestItemsQuery {
            User = user, IncludeItemTypes = kinds, Limit = limit, GroupItems = true,
            IsPlayed = user.HidePlayedInLatest ? false : null }, options)
            .Select(group => dto.GetBaseItemDto(group.Item1 is not null && group.Item2.Count > 1 ? group.Item1 : group.Item2[0], options, user)).ToArray();
        return Ok(new { ContinueWatching = dto.GetBaseItemDtos(resume.Items, options, user),
            NextUp = dto.GetBaseItemDtos(next.Items, options, user), LatestMovies = Latest([BaseItemKind.Movie]),
            LatestShows = Latest([BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode]) });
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
            var items = batch.Ids.Length == 0 ? [] : library.GetUserRootFolder().GetItems(new InternalItemsQuery(user) {
                Recursive = true, ItemIds = batch.Ids, IncludeItemTypes = Kinds, DtoOptions = Options,
                EnableTotalRecordCount = false }).Items;
            var visible = items.Select(i => i.Id).ToHashSet();
            return Ok(new { batch.Cursor, batch.HasMore, ResetRequired = cursor is null,
                Items = dto.GetBaseItemDtos(items, Options, user),
                RemovedIds = batch.Ids.Where(id => !visible.Contains(id)).Select(id => id.ToString("N")).ToArray() });
        }
        catch (CursorExpiredException) { return StatusCode(410); }
    }

    [HttpPost("Push/Register")]
    public IActionResult RegisterPush([FromBody] PushRegistrationRequest? request)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        return push.Register(user.Id, request, out var error) switch
        {
            PushMutationStatus.Ok => Ok(new { Registered = true }),
            PushMutationStatus.InvalidInput => BadRequest(new { Error = error }),
            _ => StatusCode(500, new { Error = error }),
        };
    }

    [HttpDelete("Push/Register")]
    public IActionResult UnregisterPush([FromQuery] string? deviceId)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(deviceId)) return BadRequest(new { Error = "deviceId is required." });
        return push.TryUnregister(user.Id, deviceId, out var removed, out var error) switch
        {
            PushMutationStatus.Ok => Ok(new { Removed = removed }),
            PushMutationStatus.InvalidInput => BadRequest(new { Error = error }),
            _ => StatusCode(500, new { Error = error }),
        };
    }

    [HttpPost("Push/Test")]
    public async Task<IActionResult> TestPush([FromQuery] string? deviceId = null, CancellationToken cancellationToken = default)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        var (sent, failed) = await push.SendTestAsync(user.Id, deviceId, cancellationToken).ConfigureAwait(false);
        return Ok(new { Sent = sent, Failed = failed });
    }
}
