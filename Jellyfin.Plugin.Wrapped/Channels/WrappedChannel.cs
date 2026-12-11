using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
/// </summary>
public class WrappedChannel : IChannel, IHasCacheKey, IRequiresMediaInfoCallback, ISupportsLatestMedia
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
        var visible = !string.IsNullOrWhiteSpace(userId) && (config?.IsUserPublished(userId) ?? false);
        return $"{userId ?? "anon"}_{year}_{DataVersion}_{(visible ? "pub" : "hidden")}";
    }

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        var year = config?.GetEffectiveYear() ?? DateTime.UtcNow.Year;

        if (config is null || query.UserId == Guid.Empty || !config.IsUserPublished(query.UserId))
        {
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };
        }

        var user = _userManager.GetUserById(query.UserId);
        if (user is null)
        {
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };
        }

        var videoPath = WrappedVideoGenerator.GetVideoPath(year, user.Id);
        var stats = await _videoGenerator.ReadCachedStatsAsync(year, user.Id, cancellationToken).ConfigureAwait(false);

        if (!File.Exists(videoPath) || stats is null)
        {
            _logger.LogDebug(
                "Wrapped video not yet generated for published user {Username} ({Year})",
                user.Username,
                year);
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };
        }

        var itemId = $"{year}_{user.Id:N}";
        var runTimeTicks = _videoGenerator.EstimateVideoDurationTicks(stats);

        var item = new ChannelItemInfo
        {
            Id = itemId,
            Name = $"{year} Jellyfin Wrapped — {user.Username}",
            Overview = stats.FormatOverview(),
            Type = ChannelItemType.Media,
            ContentType = ChannelMediaContentType.Movie,
            MediaType = ChannelMediaType.Video,
            ProductionYear = year,
            PremiereDate = new DateTime(year, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            DateCreated = stats.GeneratedAt.UtcDateTime,
            DateModified = stats.GeneratedAt.UtcDateTime,
            RunTimeTicks = runTimeTicks,
            Genres = stats.TopGenres.Select(g => g.Name).ToList(),
            MediaSources =
            [
                BuildMediaSource(itemId, videoPath, runTimeTicks)
            ]
        };

        return new ChannelItemResult
        {
            Items = [item],
            TotalRecordCount = 1
        };
    }

    /// <inheritdoc />
    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.UserId, out var userGuid))
        {
            return [];
        }

        var result = await GetChannelItems(new InternalChannelItemQuery { UserId = userGuid }, cancellationToken).ConfigureAwait(false);
        return result.Items;
    }

    /// <inheritdoc />
    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        if (!TryParseItemId(id, out var year, out var userId))
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
        }

        var videoPath = WrappedVideoGenerator.GetVideoPath(year, userId);
        if (!File.Exists(videoPath))
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
        }

        return Task.FromResult<IEnumerable<MediaSourceInfo>>([BuildMediaSource(id, videoPath, null)]);
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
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

    private static MediaSourceInfo BuildMediaSource(string id, string videoPath, long? runTimeTicks)
    {
        var mediaSourceGuid = new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"jellyfin-wrapped:{id}")));
        long? fileSize = File.Exists(videoPath) ? new FileInfo(videoPath).Length : null;

        return new MediaSourceInfo
        {
            Id = mediaSourceGuid.ToString("N"),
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

    private static bool TryParseItemId(string id, out int year, out Guid userId)
    {
        year = 0;
        userId = Guid.Empty;
        var parts = id.Split('_');
        if (parts.Length != 2)
        {
            return false;
        }

        return int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out year)
            && Guid.TryParse(parts[1], out userId);
    }
}
