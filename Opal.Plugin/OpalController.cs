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
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Opal.Plugin;

[ApiController, Authorize, Route("Opal")]
public sealed class OpalController(IUserManager users, ILibraryManager library, IDtoService dto,
    ITVSeriesManager tv, IUserViewManager views, ChangeJournal journal, PushNotificationService push) : ControllerBase
{
    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
    // The fields Opal stores for a list item. Opal loads full details when a title is opened, so the feed stays light.
    internal static DtoOptions ChangesOptions => new() { Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
        ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds], EnableUserData = true };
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
        List<Tuple<BaseItem, List<BaseItem>>> Latest(BaseItemKind[] kinds, Guid parent) => views.GetLatestItems(new LatestItemsQuery {
            User = user, ParentId = parent, IncludeItemTypes = kinds, Limit = limit, GroupItems = true,
            IsPlayed = user.HidePlayedInLatest ? false : null }, options);
        BaseItemDto[] Dtos(IEnumerable<BaseItem> items) => items.Select(item => dto.GetBaseItemDto(item, options, user)).ToArray();
        BaseItemKind[] showKinds = [BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
        // Ask each TV library separately so Jellyfin groups shows before applying the limit,
        // and one busy library can't crowd out the others.
        var tvLibraries = views.GetUserViews(new UserViewQuery { User = user })
            .Where(view => !excluded.Contains(view.Id) && view is IHasCollectionType { CollectionType: null or CollectionType.tvshows })
            .Select(view => view.Id).ToArray();
        var showGroups = tvLibraries.Length == 0 ? Latest(showKinds, Guid.Empty) : tvLibraries.SelectMany(id => Latest(showKinds, id));
        return Ok(new { ContinueWatching = dto.GetBaseItemDtos(resume.Items, options, user),
            NextUp = dto.GetBaseItemDtos(next.Items, options, user),
            LatestMovies = Dtos(Latest([BaseItemKind.Movie], Guid.Empty).Select(Representative)),
            LatestShows = Dtos(NewestFirst(showGroups, limit)) });
    }

    /// The item a Latest row shows: the group's show or season when it holds several additions, otherwise the addition itself.
    internal static BaseItem Representative(Tuple<BaseItem, List<BaseItem>> group) =>
        group.Item1 is not null && group.Item2.Count > 1 ? group.Item1 : group.Item2[0];

    /// Merges Latest groups from several libraries, newest addition first. Ties keep their response order.
    internal static BaseItem[] NewestFirst(IEnumerable<Tuple<BaseItem, List<BaseItem>>> groups, int limit) => groups
        .Select(group => (Item: Representative(group), Added: group.Item2.Max(item => item.DateCreated)))
        .DistinctBy(entry => entry.Item.Id)
        .OrderByDescending(entry => entry.Added)
        .Take(limit)
        .Select(entry => entry.Item)
        .ToArray();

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
                Recursive = true, ItemIds = batch.Ids, IncludeItemTypes = Kinds, DtoOptions = ChangesOptions,
                EnableTotalRecordCount = false }).Items;
            var visible = items.Select(i => i.Id).ToHashSet();
            return Ok(new { batch.Cursor, batch.HasMore, ResetRequired = cursor is null,
                Items = dto.GetBaseItemDtos(items, ChangesOptions, user),
                MetadataChangedIds = batch.MetadataIds.Where(visible.Contains).Select(id => id.ToString("N")).ToArray(),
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
