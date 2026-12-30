using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Opal.Plugin;

internal sealed class FakeCompanionEntityAccess : ICompanionEntityAccess
{
    public Dictionary<Guid, IReadOnlyList<BaseItem>> SeasonsBySeries { get; } = [];
    public Dictionary<Guid, IReadOnlyList<BaseItem>> EpisodesBySeries { get; } = [];
    public Dictionary<Guid, IReadOnlyList<BaseItem>> LocalTrailersByItem { get; } = [];
    public Dictionary<Guid, IReadOnlyList<BaseItem>> SpecialFeaturesByItem { get; } = [];
    public List<Guid> LocalTrailerCalls { get; } = [];
    public List<Guid> SpecialFeatureCalls { get; } = [];
    public HashSet<Guid> HiddenItemIds { get; } = [];

    public IReadOnlyList<BaseItem> GetSeasons(Series series, User user, DtoOptions options) =>
        SeasonsBySeries.TryGetValue(series.Id, out var items) ? items : [];

    public IReadOnlyList<BaseItem> GetEpisodes(Series series, User user, DtoOptions options, bool includeMissing) =>
        EpisodesBySeries.TryGetValue(series.Id, out var items) ? items : [];

    public IReadOnlyList<BaseItem> GetLocalTrailers(BaseItem item, User user)
    {
        LocalTrailerCalls.Add(item.Id);
        return LocalTrailersByItem.TryGetValue(item.Id, out var items) ? items : [];
    }

    public IReadOnlyList<BaseItem> GetSpecialFeatures(BaseItem item, User user)
    {
        SpecialFeatureCalls.Add(item.Id);
        return SpecialFeaturesByItem.TryGetValue(item.Id, out var items) ? items : [];
    }

    public bool IsVisibleStandalone(BaseItem item, User user) => !HiddenItemIds.Contains(item.Id);
}
