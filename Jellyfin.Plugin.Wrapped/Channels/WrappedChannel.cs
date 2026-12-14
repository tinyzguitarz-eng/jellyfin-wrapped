using System.Globalization;
using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Services;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Channels;

/// <summary>
/// Native Jellyfin Channel (IChannel) that surfaces each user's personalized Wrapped video
/// once the admin has sent/published it (immediately or via a scheduled send time).
///
/// Multi-user isolation:
/// Jellyfin's ChannelManager shares one database parent folder for a Channel and removes any
/// existing items missing from GetChannelItems (deadIds). To prevent users from deleting each
/// other's items, GetChannelItems returns all currently published users' Wrapped items, each
/// tagged with a unique per-user tag ("jfwrapped{userId:N}") while WrappedAccessService blocks
/// other users' tags via PreferenceKind.BlockedTags.
/// </summary>
public class WrappedChannel : IChannel, IHasCacheKey, ISupportsLatestMedia
{
    private readonly IUserManager _userManager;
    private readonly WrappedVideoGenerator _videoGenerator;
    private readonly ILogger<WrappedChannel> _logger;

    public WrappedChannel(
        IUserManager userManager,
        WrappedVideoGenerator videoGenerator,
        ILogger<WrappedChannel> logger)
    {
        _userManager = userManager;
        _videoGenerator = videoGenerator;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name =>
        string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.ChannelName)
            ? "Jellyfin Wrapped"
            : Plugin.Instance.Configuration.ChannelName;

    /// <inheritdoc />
    public string Description => "Your personalized year in review, powered by Tracearr.";

    /// <inheritdoc />
    public string DataVersion => Plugin.Instance?.Configuration.DataVersion ?? "1";

    /// <inheritdoc />
    public string HomePageUrl => string.Empty;

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures()
    {
        return new InternalChannelFeatures
        {
            ContentTypes = [ChannelMediaContentType.Movie, ChannelMediaContentType.Clip],
            MediaTypes = [ChannelMediaType.Video],
            AutoRefreshLevels = 1,
            SupportsContentDownloading = true
        };
    }

    /// <inheritdoc />
    public bool IsEnabledFor(string userId)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !Guid.TryParse(userId, out var userGuid))
        {
            return false;
        }

        if (!config.IsUserPublished(userGuid))
        {
            return false;
        }

        var year = config.GetEffectiveYear();
        return File.Exists(WrappedVideoGenerator.GetVideoPath(year, userGuid));
    }

    /// <inheritdoc />
    public string? GetCacheKey(string? userId)
    {
        var config = Plugin.Instance?.Configuration;
        var year = config?.GetEffectiveYear() ?? DateTime.UtcNow.Year;
        var schedulePassed = config?.ScheduledPublishUtc.HasValue == true && DateTime.UtcNow >= config.ScheduledPublishUtc.Value;
        return $"v2_{year}_{DataVersion}_{(schedulePassed ? "sched" : "manual")}";
    }

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };
        }

        var year = config.GetEffectiveYear();
        var dataVersionUtc = ParseDataVersionTimestamp(config.DataVersion);
        var items = new List<ChannelItemInfo>();

        foreach (var user in _userManager.GetUsers())
        {
            if (!config.IsUserPublished(user.Id))
            {
                continue;
            }

            var videoPath = WrappedVideoGenerator.GetVideoPath(year, user.Id);
            if (!File.Exists(videoPath))
            {
                continue;
            }

            var stats = await _videoGenerator.ReadCachedStatsAsync(year, user.Id, cancellationToken).ConfigureAwait(false);
            if (stats is null)
            {
                continue;
            }

            var runTimeTicks = _videoGenerator.EstimateVideoDurationTicks(stats);
            var modifiedUtc = stats.GeneratedAt.UtcDateTime > dataVersionUtc
                ? stats.GeneratedAt.UtcDateTime
                : dataVersionUtc;

            items.Add(BuildChannelItem(
                user.Id,
                user.Username,
                year,
                stats.FormatOverview(),
                stats.TopGenres.Select(g => g.Name).ToList(),
                stats.GeneratedAt.UtcDateTime,
                modifiedUtc,
                videoPath,
                runTimeTicks));
        }

        _logger.LogDebug("WrappedChannel.GetChannelItems returning {Count} published item(s) for year {Year}", items.Count, year);

        return new ChannelItemResult
        {
            Items = items,
            TotalRecordCount = items.Count
        };
    }

    /// <inheritdoc />
    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
    {
        var result = await GetChannelItems(new InternalChannelItemQuery(), cancellationToken).ConfigureAwait(false);
        return result.Items;
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        var assembly = typeof(WrappedChannel).Assembly;
        var logoResource = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("logo.jpg", StringComparison.OrdinalIgnoreCase));

        if (logoResource is not null)
        {
            var stream = assembly.GetManifestResourceStream(logoResource);
            if (stream is not null)
            {
                return Task.FromResult(new DynamicImageResponse
                {
                    Format = ImageFormat.Jpg,
                    HasImage = true,
                    Stream = stream
                });
            }
        }

        var bannerPath = _videoGenerator.EnsureChannelBanner();
        return Task.FromResult(new DynamicImageResponse
        {
            Format = ImageFormat.Png,
            HasImage = File.Exists(bannerPath),
            Path = bannerPath,
            Protocol = MediaProtocol.File
        });
    }

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages()
    {
        return [ImageType.Primary, ImageType.Thumb];
    }

    /// <summary>
    /// Builds a ChannelItemInfo with a valid static MediaSourceInfo whose Id is intentionally null
    /// so Jellyfin's ChannelManager.NormalizeMediaSources assigns item.Id.ToString("N").
    /// That guarantees MediaSourceManager.GetStaticMediaSources keeps the source AND
    /// DynamicHlsHelper.GetMasterPlaylistInternal parses the GUID cleanly.
    /// </summary>
    public static ChannelItemInfo BuildChannelItem(
        Guid userId,
        string username,
        int year,
        string overview,
        List<string> genres,
        DateTime dateCreatedUtc,
        DateTime dateModifiedUtc,
        string videoPath,
        long runTimeTicks)
    {
        // "v2_" prefix ensures a clean entity creation when upgrading from v0.2.4/v0.2.5 so Tags and
        // channelmediasourceinfos.json are written fresh.
        var externalId = $"v2_{year}_{userId:N}";

        return new ChannelItemInfo
        {
            Id = externalId,
            Name = $"{year} Jellyfin Wrapped — {username}",
            Overview = overview,
            Type = ChannelItemType.Media,
            ContentType = ChannelMediaContentType.Movie,
            MediaType = ChannelMediaType.Video,
            OfficialRating = "G",
            ProductionYear = year,
            PremiereDate = new DateTime(year, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            DateCreated = dateCreatedUtc,
            DateModified = dateModifiedUtc,
            RunTimeTicks = runTimeTicks,
            Genres = genres,
            Tags = [WrappedAccessService.GetUserTag(userId)],
            MediaSources = [BuildMediaSource(videoPath, runTimeTicks)]
        };
    }

    public static MediaSourceInfo BuildMediaSource(string videoPath, long? runTimeTicks)
    {
        long? fileSize = File.Exists(videoPath) ? new FileInfo(videoPath).Length : null;

        return new MediaSourceInfo
        {
            // IMPORTANT: Leave Id null so ChannelManager.NormalizeMediaSources assigns item.Id.ToString("N").
            // Setting a custom GUID here causes Jellyfin 12's MediaSourceManager.GetStaticMediaSources to
            // filter the source out (because sourceId != item.Id), resulting in IndexOutOfRangeException!
            Id = null,
            Name = Path.GetFileNameWithoutExtension(videoPath),
            Path = videoPath,
            Protocol = MediaProtocol.File,
            Container = "mp4",
            Size = fileSize,
            Bitrate = 2_128_000,
            IsRemote = false,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            RunTimeTicks = runTimeTicks,
            VideoType = VideoType.VideoFile,
            DefaultAudioStreamIndex = 1,
            MediaStreams =
            [
                new MediaStream
                {
                    Type = MediaStreamType.Video,
                    Index = 0,
                    Codec = "h264",
                    Profile = "High",
                    PixelFormat = "yuv420p",
                    Width = 1920,
                    Height = 1080,
                    AverageFrameRate = 30f,
                    RealFrameRate = 30f,
                    BitRate = 2_000_000,
                    IsDefault = true
                },
                new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Index = 1,
                    Codec = "aac",
                    Channels = 2,
                    SampleRate = 48000,
                    BitRate = 128_000,
                    IsDefault = true
                }
            ]
        };
    }

    private static DateTime ParseDataVersionTimestamp(string? dataVersion)
    {
        if (long.TryParse(dataVersion, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSec) && unixSec > 1_700_000_000)
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;
        }

        return DateTime.UtcNow;
    }
}
