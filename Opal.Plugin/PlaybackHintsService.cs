using System.Text.Json.Serialization;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaSegments;

namespace Opal.Plugin;

public sealed class PlaybackStartupHintsDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MediaSegmentDto>? MediaSegments { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<int, TrickplayInfoDto>>? Trickplay { get; init; }
}

/// Collects optional MediaSegments (Intro/Outro/Recap) and Trickplay metadata for playback startup,
/// degrading silently to null whenever providers are absent or fail.
public sealed class PlaybackHintsService(
    IMediaSegmentManager mediaSegments,
    ITrickplayManager trickplay,
    ILibraryManager? library = null)
{
    private static readonly MediaSegmentType[] StartupSegmentTypes =
    [
        MediaSegmentType.Intro,
        MediaSegmentType.Outro,
        MediaSegmentType.Recap,
    ];

    public async Task<PlaybackStartupHintsDto?> GetHintsAsync(
        BaseItem item,
        CancellationToken cancellationToken = default)
    {
        if (item is null || item.Id == Guid.Empty)
        {
            return null;
        }

        IReadOnlyList<MediaSegmentDto>? segments = null;
        try
        {
            if (mediaSegments.IsTypeSupported(item))
            {
                var options = library?.GetLibraryOptions(item) ?? new LibraryOptions();
                var fetched = await mediaSegments
                    .GetSegmentsAsync(item, StartupSegmentTypes, options, filterByProvider: true)
                    .ConfigureAwait(false);
                if (fetched is not null)
                {
                    var list = fetched.ToArray();
                    if (list.Length > 0)
                    {
                        segments = list;
                    }
                }
            }
        }
        catch
        {
            // Missing or failing segment provider must never fail detail loading.
        }

        Dictionary<string, Dictionary<int, TrickplayInfoDto>>? trickplayMap = null;
        try
        {
            var manifest = await trickplay.GetTrickplayManifest(item).ConfigureAwait(false);
            if (manifest is { Count: > 0 })
            {
                trickplayMap = new Dictionary<string, Dictionary<int, TrickplayInfoDto>>(manifest.Count, StringComparer.Ordinal);
                foreach (var (sourceId, resolutions) in manifest)
                {
                    if (string.IsNullOrEmpty(sourceId) || resolutions is not { Count: > 0 }) continue;
                    var widths = new Dictionary<int, TrickplayInfoDto>(resolutions.Count);
                    foreach (var (width, info) in resolutions)
                    {
                        if (info is not null)
                        {
                            widths[width] = new TrickplayInfoDto(info);
                        }
                    }
                    if (widths.Count > 0)
                    {
                        trickplayMap[sourceId] = widths;
                    }
                }
                if (trickplayMap.Count == 0)
                {
                    trickplayMap = null;
                }
            }
        }
        catch
        {
            // Missing or failing trickplay metadata must never fail detail loading.
        }

        if (segments is null && trickplayMap is null)
        {
            return null;
        }

        return new PlaybackStartupHintsDto
        {
            MediaSegments = segments,
            Trickplay = trickplayMap,
        };
    }
}
