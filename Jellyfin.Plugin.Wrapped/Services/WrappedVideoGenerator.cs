using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Models;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Jellyfin.Plugin.Wrapped.Services;

/// <summary>
/// Renders Apple Music Replay-inspired personalized Wrapped slides (frosted glass cards,
/// staggered entrance animations, animated counters &amp; bars, ambient glow) and encodes
/// smooth 1080p MP4 videos with FFmpeg xfade transitions.
/// </summary>
public class WrappedVideoGenerator
{
    private const int SlideWidth = 1920;
    private const int SlideHeight = 1080;
    private const int MotionBgWidth = 2304;  // 1.2x of 1920 for zero-copy 30fps FFmpeg panning
    private const int MotionBgHeight = 1296; // 1.2x of 1080
    private const int TargetFps = 30;
    private const int EntranceFrames = 24;   // 0.80s @ 30fps
    private const double TransitionDurationSeconds = 0.50; // 15 frames @ 30fps

    private static readonly string[] AutoTransitions =
    [
        "smoothleft",
        "fade",
        "smoothup",
        "fade",
        "smoothleft",
        "fade"
    ];

    private readonly IMediaEncoder _mediaEncoder;
    private readonly TracearrClient _tracearrClient;
    private readonly WrappedStatsService _statsService;
    private readonly IUserManager? _userManager;
    private readonly ILogger<WrappedVideoGenerator> _logger;

    private readonly Dictionary<string, (FontFamily Regular, FontFamily Bold)> _fontPairs;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new();
    private readonly ConcurrentDictionary<string, Image<Rgba32>> _backdropCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> ArtisticBackdropFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["art_aurora"] = "bg_liquid_aurora.jpg",
        ["art_cinema"] = "bg_cinema_bokeh.jpg",
        ["art_ocean"] = "bg_bioluminescent_ocean.jpg",
        ["art_nebula"] = "bg_cosmic_nebula.jpg"
    };

    private static readonly Dictionary<string, (string ArtKey, string AccentHex)> ArtisticMixBySlide = new(StringComparer.OrdinalIgnoreCase)
    {
        [WrappedCardKeys.Intro] = ("art_aurora", "#C084FC"),
        [WrappedCardKeys.Overview] = ("art_ocean", "#2DD4BF"),
        [WrappedCardKeys.TopShows] = ("art_nebula", "#A855F7"),
        [WrappedCardKeys.TopMovies] = ("art_cinema", "#F59E0B"),
        [WrappedCardKeys.TopGenres] = ("art_aurora", "#EC4899"),
        [WrappedCardKeys.Habits] = ("art_ocean", "#38BDF8"),
        [WrappedCardKeys.Outro] = ("art_nebula", "#C084FC")
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static readonly IReadOnlyList<string> AvailableFonts =
    [
        "Roboto",
        "Poppins",
        "DMSerifDisplay",
        "SpaceMono"
    ];

    public WrappedVideoGenerator(
        IMediaEncoder mediaEncoder,
        TracearrClient tracearrClient,
        WrappedStatsService statsService,
        ILogger<WrappedVideoGenerator> logger,
        IUserManager? userManager = null)
    {
        _mediaEncoder = mediaEncoder;
        _tracearrClient = tracearrClient;
        _statsService = statsService;
        _userManager = userManager;
        _logger = logger;

        var fonts = new FontCollection();
        var robotoReg = LoadEmbeddedFont(fonts, "Roboto-Regular.ttf");
        var robotoBold = LoadEmbeddedFont(fonts, "Roboto-Bold.ttf");
        var poppinsReg = TryLoadEmbeddedFont(fonts, "Poppins-Regular.ttf") ?? robotoReg;
        var poppinsBold = TryLoadEmbeddedFont(fonts, "Poppins-Bold.ttf") ?? robotoBold;
        var dmSerif = TryLoadEmbeddedFont(fonts, "DMSerifDisplay-Regular.ttf") ?? robotoBold;
        var spaceReg = TryLoadEmbeddedFont(fonts, "SpaceMono-Regular.ttf") ?? robotoReg;
        var spaceBold = TryLoadEmbeddedFont(fonts, "SpaceMono-Bold.ttf") ?? robotoBold;

        _fontPairs = new Dictionary<string, (FontFamily Regular, FontFamily Bold)>(StringComparer.OrdinalIgnoreCase)
        {
            ["Roboto"] = (robotoReg, robotoBold),
            ["Poppins"] = (poppinsReg, poppinsBold),
            ["DMSerifDisplay"] = (robotoReg, dmSerif),
            ["SpaceMono"] = (spaceReg, spaceBold)
        };
    }

    public static string GetUserDirectory(int year, Guid userId)
    {
        var root = Plugin.Instance?.WrappedDataPath ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jellyfin-wrapped");
        return System.IO.Path.Combine(root, year.ToString(CultureInfo.InvariantCulture), userId.ToString("N"));
    }

    public static string GetVideoPath(int year, Guid userId) => System.IO.Path.Combine(GetUserDirectory(year, userId), "wrapped.mp4");

    public static string GetPosterPath(int year, Guid userId) => System.IO.Path.Combine(GetUserDirectory(year, userId), "poster.png");

    public static string GetStatsPath(int year, Guid userId) => System.IO.Path.Combine(GetUserDirectory(year, userId), "stats.json");

    public static string GetChannelBannerPath()
    {
        var root = Plugin.Instance?.WrappedDataPath ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jellyfin-wrapped");
        return System.IO.Path.Combine(root, "channel-poster.png");
    }

    /// <summary>
    /// Ensures a generic channel-level poster exists for GetChannelImage.
    /// </summary>
    public string EnsureChannelBanner()
    {
        var path = GetChannelBannerPath();
        if (File.Exists(path))
        {
            return path;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var year = Plugin.Instance?.Configuration.GetEffectiveYear() ?? DateTime.UtcNow.Year;
        var theme = Plugin.Instance?.Configuration.Theme ?? new WrappedThemeSettings();
        RenderPosterImage(path, year, null, null, theme);
        return path;
    }

    /// <summary>
    /// Reads cached stats for a user if previously generated.
    /// </summary>
    public async Task<UserWrappedStats?> ReadCachedStatsAsync(int year, Guid userId, CancellationToken cancellationToken)
    {
        var path = GetStatsPath(year, userId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var fs = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<UserWrappedStats>(fs, JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read cached stats at {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Builds realistic sample stats for previewing slides before a user's Wrapped has been generated.
    /// </summary>
    public static UserWrappedStats BuildSampleStats(Guid userId, string username, int year)
    {
        return new UserWrappedStats
        {
            JellyfinUserId = userId,
            Username = string.IsNullOrWhiteSpace(username) ? "Viewer" : username,
            Year = year,
            TotalWatchTimeMs = 1_125_000_000,
            TotalPlays = 418,
            MoviesWatched = 84,
            UniqueMovies = 76,
            EpisodesWatched = 334,
            UniqueShows = 19,
            TopShows =
            [
                new RankedStatItem { Name = "Severance", Count = 28, WatchTimeMs = 98_000_000 },
                new RankedStatItem { Name = "Ozark", Count = 24, WatchTimeMs = 86_000_000 },
                new RankedStatItem { Name = "Andor", Count = 18, WatchTimeMs = 62_000_000 },
                new RankedStatItem { Name = "The Bear", Count = 22, WatchTimeMs = 44_000_000 },
                new RankedStatItem { Name = "Silo", Count = 14, WatchTimeMs = 41_000_000 }
            ],
            TopMovies =
            [
                new RankedStatItem { Name = "Dune: Part Two (2024)", Count = 3, WatchTimeMs = 29_800_000 },
                new RankedStatItem { Name = "Interstellar (2014)", Count = 2, WatchTimeMs = 20_200_000 },
                new RankedStatItem { Name = "Blade Runner 2049 (2017)", Count = 2, WatchTimeMs = 19_600_000 },
                new RankedStatItem { Name = "Arrival (2016)", Count = 2, WatchTimeMs = 13_900_000 },
                new RankedStatItem { Name = "Spider-Man: Across the Spider-Verse (2023)", Count = 1, WatchTimeMs = 8_400_000 }
            ],
            TopGenres =
            [
                new RankedStatItem { Name = "Sci-Fi", Count = 164 },
                new RankedStatItem { Name = "Drama", Count = 142 },
                new RankedStatItem { Name = "Thriller", Count = 98 },
                new RankedStatItem { Name = "Comedy", Count = 74 },
                new RankedStatItem { Name = "Action", Count = 61 }
            ],
            FavoriteDevice = "Moonfin",
            FavoriteDevicePlays = 342,
            MostActiveMonth = "November",
            MostActiveMonthMs = 172_800_000,
            FavoriteDayOfWeek = "Saturday",
            LongestBingeDate = "November 14, " + year,
            LongestBingeMs = 28_800_000,
            ServerWatchTimeRank = 1,
            TotalRankedUsers = 5,
            MonthlyPlays = [24, 31, 28, 35, 29, 41, 38, 33, 45, 52, 68, 44]
        };
    }

    /// <summary>
    /// Renders a single settled slide (progress = 1.0) in memory as a PNG byte array for live preview.
    /// </summary>
    public byte[] RenderSlidePreviewPng(
        UserWrappedStats stats,
        string slideKey,
        WrappedThemeSettings? themeOverride = null,
        int previewWidth = 960,
        float animProgress = 1.0f,
        Image<Rgba32>? avatarOverride = null)
    {
        var theme = themeOverride ?? Plugin.Instance?.Configuration.Theme ?? new WrappedThemeSettings();
        using var loadedAvatar = avatarOverride is null ? TryLoadUserAvatar(stats.JellyfinUserId) : null;
        var effectiveAvatar = avatarOverride ?? loadedAvatar;
        using var img = RenderSingleSlideImage(stats, slideKey, theme, Math.Clamp(animProgress, 0f, 1f), 0.0, effectiveAvatar);

        if (previewWidth > 0 && previewWidth < SlideWidth)
        {
            var previewHeight = (int)Math.Round(previewWidth * (SlideHeight / (double)SlideWidth));
            img.Mutate(ctx => ctx.Resize(previewWidth, previewHeight));
        }

        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Generates (or regenerates) stats, poster, and animated MP4 video for a single Jellyfin user.
    /// </summary>
    public async Task<UserWrappedStats> GenerateForUserAsync(
        Guid userId,
        string username,
        int year,
        IReadOnlyList<TracearrUser>? prefetchedTracearrUsers,
        CancellationToken cancellationToken)
    {
        var lockKey = $"{year}_{userId:N}";
        var gate = _userLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = Plugin.Instance?.Configuration;
            var theme = config?.Theme ?? new WrappedThemeSettings();
            var enabledCards = config?.GetEnabledCardsForUser(userId) ?? [.. WrappedCardKeys.All];

            IReadOnlyList<TracearrUser> tracearrUsers = prefetchedTracearrUsers ?? [];
            if (prefetchedTracearrUsers is null &&
                config is not null &&
                !string.IsNullOrWhiteSpace(config.TracearrUrl) &&
                !string.IsNullOrWhiteSpace(config.TracearrApiKey))
            {
                tracearrUsers = await _tracearrClient
                    .GetUsersAsync(config.TracearrUrl, config.TracearrApiKey, cancellationToken)
                    .ConfigureAwait(false);
            }

            var stats = await _statsService
                .BuildUserStatsAsync(userId, username, tracearrUsers, year, cancellationToken)
                .ConfigureAwait(false);

            var outDir = GetUserDirectory(year, userId);
            Directory.CreateDirectory(outDir);

            // Save stats.json
            var statsPath = GetStatsPath(year, userId);
            var json = JsonSerializer.Serialize(stats, JsonOptions);
            await File.WriteAllTextAsync(statsPath, json, cancellationToken).ConfigureAwait(false);

            // Render poster.png
            var posterPath = GetPosterPath(year, userId);
            RenderPosterImage(posterPath, year, username, stats, theme);

            var slidesDir = System.IO.Path.Combine(outDir, "slides");
            if (Directory.Exists(slidesDir))
            {
                Directory.Delete(slidesDir, true);
            }

            Directory.CreateDirectory(slidesDir);

            var slideKeys = GetEffectiveSlideKeys(stats, enabledCards);
            var slideDuration = Math.Clamp(config?.SlideDurationSeconds ?? 5, 2, 15);
            var animStyle = (theme.AnimationStyle ?? "replay").Trim().ToLowerInvariant();
            var videoPath = GetVideoPath(year, userId);

            using var userAvatar = TryLoadUserAvatar(userId);

            if (animStyle == "classic")
            {
                var stillPaths = RenderStillSlides(stats, slideKeys, slidesDir, theme, userAvatar);
                await EncodeSimpleConcatAsync(stillPaths, videoPath, slideDuration, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var useCardAnimations = animStyle != "smooth";
                await RenderAndEncode30FpsLayeredVideoAsync(
                    stats,
                    slideKeys,
                    slidesDir,
                    theme,
                    slideDuration,
                    useCardAnimations,
                    userAvatar,
                    videoPath,
                    cancellationToken).ConfigureAwait(false);
            }

            try
            {
                Directory.Delete(slidesDir, true);
            }
            catch
            {
                // Ignore cleanup failure
            }

            _logger.LogInformation(
                "Generated {Year} Wrapped video ({Style}) for {Username} ({Slides} slides, {Plays} plays, {Hours}h) at {Path}",
                year,
                animStyle,
                username,
                slideKeys.Count,
                stats.TotalPlays,
                stats.TotalHours,
                videoPath);

            return stats;
        }
        finally
        {
            gate.Release();
        }
    }

    public long EstimateVideoDurationTicks(UserWrappedStats stats)
    {
        var config = Plugin.Instance?.Configuration;
        var enabledCards = config?.GetEnabledCardsForUser(stats.JellyfinUserId) ?? [.. WrappedCardKeys.All];
        var slideCount = Math.Max(1, GetEffectiveSlideKeys(stats, enabledCards).Count);
        var slideDuration = Math.Clamp(config?.SlideDurationSeconds ?? 5, 2, 15);
        var animStyle = (config?.Theme?.AnimationStyle ?? "replay").Trim().ToLowerInvariant();

        double totalSec = slideCount * slideDuration;
        if (animStyle != "classic" && slideCount > 1)
        {
            totalSec -= (slideCount - 1) * TransitionDurationSeconds;
        }

        return TimeSpan.FromSeconds(Math.Max(2, totalSec)).Ticks;
    }

    public static List<string> GetEffectiveSlideKeys(UserWrappedStats stats, IReadOnlyList<string> enabledCards)
    {
        if (stats.TotalPlays == 0)
        {
            return [WrappedCardKeys.Intro, "empty"];
        }

        var result = new List<string>();
        foreach (var key in enabledCards)
        {
            switch (key.ToLowerInvariant())
            {
                case WrappedCardKeys.Intro:
                case WrappedCardKeys.Overview:
                case WrappedCardKeys.Outro:
                    result.Add(key.ToLowerInvariant());
                    break;
                case WrappedCardKeys.TopShows:
                    if (stats.TopShows.Count > 0) result.Add(WrappedCardKeys.TopShows);
                    break;
                case WrappedCardKeys.TopMovies:
                    if (stats.TopMovies.Count > 0) result.Add(WrappedCardKeys.TopMovies);
                    break;
                case WrappedCardKeys.TopGenres:
                    if (stats.TopGenres.Count > 0) result.Add(WrappedCardKeys.TopGenres);
                    break;
                case WrappedCardKeys.Habits:
                    if ((stats.MonthlyPlays?.Any(c => c > 0) ?? false) || !string.IsNullOrWhiteSpace(stats.MostActiveMonth))
                    {
                        result.Add(WrappedCardKeys.Habits);
                    }

                    break;
            }
        }

        if (result.Count == 0)
        {
            result.Add(WrappedCardKeys.Intro);
        }

        return result;
    }

    private List<string> RenderStillSlides(
        UserWrappedStats stats,
        List<string> slideKeys,
        string slidesDir,
        WrappedThemeSettings theme,
        Image<Rgba32>? userAvatar = null)
    {
        var paths = new string[slideKeys.Count];
        var parallelOpts = new ParallelOptions { MaxDegreeOfParallelism = 2 };
        Parallel.For(0, slideKeys.Count, parallelOpts, i =>
        {
            var path = System.IO.Path.Combine(slidesDir, $"slide_{i + 1:D2}_{slideKeys[i]}.png");
            using var img = RenderSingleSlideImage(stats, slideKeys[i], theme, 1.0f, 0.0, userAvatar);
            img.SaveAsPng(path);
            paths[i] = path;
        });
        return paths.ToList();
    }

    /// <summary>
    /// Renders a locked 30 fps 1080p MP4 using a fast two-layer FFmpeg compositor:
    /// 1) Oversized 2304x1296 background per slide animated natively in FFmpeg at true 30 fps (zero-copy crop pan).
    /// 2) Lightweight transparent foreground PNGs for only the 0.8s entrance (24 frames @ 30 fps), held via overlay eof_action=repeat.
    /// 3) True 30 fps pairwise xfade transitions (0.5s) stitched with zero-reencode stream copy (-c:v copy).
    /// Peak FFmpeg RAM stays ~100 MB while delivering 4x smoother hold motion and faster generation.
    /// </summary>
    private async Task RenderAndEncode30FpsLayeredVideoAsync(
        UserWrappedStats stats,
        List<string> slideKeys,
        string slidesDir,
        WrappedThemeSettings theme,
        int slideDurationSeconds,
        bool animateEntrance,
        Image<Rgba32>? userAvatar,
        string outputMp4Path,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            throw new InvalidOperationException("Jellyfin FFmpeg encoder path is not configured.");
        }

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = 2,
            CancellationToken = cancellationToken
        };

        int slideCount = slideKeys.Count;
        var bgPaths = new string[slideCount];
        var fgPatterns = new string[slideCount];
        var fgFirstPaths = new string[slideCount];
        var fgFinalPaths = new string[slideCount];
        var slideStartPhases = new double[slideCount];
        var slideBodyDurs = new double[slideCount];

        // 1. Render 1 oversized background JPG + lightweight transparent foreground PNGs per slide
        for (int s = 0; s < slideCount; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = slideKeys[s];
            slideStartPhases[s] = s * 2.1; // distinct starting phase per slide for varied motion

            // One oversized 2304x1296 background image per slide (fast JPEG)
            var bgPath = System.IO.Path.Combine(slidesDir, $"s{s:D2}_bg.jpg");
            using (var bgImg = CreateOversizedSlideBackground(key, theme))
            {
                bgImg.SaveAsJpeg(bgPath, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 92 });
            }

            bgPaths[s] = bgPath;

            if (animateEntrance)
            {
                fgPatterns[s] = System.IO.Path.Combine(slidesDir, $"s{s:D2}_fg_%02d.png");
                Parallel.For(0, EntranceFrames, parallelOpts, f =>
                {
                    float progress = (f + 1) / (float)EntranceFrames;
                    var fgPath = System.IO.Path.Combine(slidesDir, $"s{s:D2}_fg_{f + 1:D2}.png");
                    using var fgImg = RenderSingleSlideImage(stats, key, theme, progress, 0.0, userAvatar, transparentBackground: true);
                    fgImg.SaveAsPng(fgPath);
                });

                fgFirstPaths[s] = System.IO.Path.Combine(slidesDir, $"s{s:D2}_fg_01.png");
                fgFinalPaths[s] = System.IO.Path.Combine(slidesDir, $"s{s:D2}_fg_{EntranceFrames:D2}.png");
            }
            else
            {
                var singleFg = System.IO.Path.Combine(slidesDir, $"s{s:D2}_fg_01.png");
                using (var fgImg = RenderSingleSlideImage(stats, key, theme, 1.0f, 0.0, userAvatar, transparentBackground: true))
                {
                    fgImg.SaveAsPng(singleFg);
                }

                fgPatterns[s] = singleFg;
                fgFirstPaths[s] = singleFg;
                fgFinalPaths[s] = singleFg;
            }
        }

        // 2. Encode each slide body + pairwise 30 fps transitions into uniform H.264 segments
        var segmentPaths = new List<string>((slideCount * 2) - 1);
        double totalSeconds = 0;

        for (int s = 0; s < slideCount; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool isFirst = s == 0;
            bool isLast = s == slideCount - 1;

            double bodyDur = slideDurationSeconds;
            if (!isFirst) bodyDur -= TransitionDurationSeconds;
            if (!isLast) bodyDur -= TransitionDurationSeconds;
            bodyDur = Math.Max(1.0, bodyDur);
            slideBodyDurs[s] = bodyDur;

            double bodyStartOffset = isFirst ? 0.0 : TransitionDurationSeconds;
            double bodyPhase = slideStartPhases[s] + bodyStartOffset;

            var segPath = System.IO.Path.Combine(slidesDir, $"seg_{s:D2}.mp4");
            await EncodeSlideSegment30FpsAsync(
                ffmpegPath,
                bgPaths[s],
                fgPatterns[s],
                animateEntrance,
                bodyDur,
                bodyPhase,
                fadeIn: isFirst,
                fadeOut: isLast,
                segPath,
                cancellationToken).ConfigureAwait(false);

            segmentPaths.Add(segPath);
            totalSeconds += bodyDur;

            if (!isLast)
            {
                var transStyle = ResolveTransitionName(theme.TransitionStyle ?? "auto", s);
                var trPath = System.IO.Path.Combine(slidesDir, $"tr_{s:D2}.mp4");
                double prevEndPhase = bodyPhase + bodyDur;
                double nextStartPhase = slideStartPhases[s + 1];

                await EncodeTransitionSegment30FpsAsync(
                    ffmpegPath,
                    bgPaths[s],
                    fgFinalPaths[s],
                    prevEndPhase,
                    bgPaths[s + 1],
                    fgFirstPaths[s + 1],
                    nextStartPhase,
                    transStyle,
                    trPath,
                    cancellationToken).ConfigureAwait(false);

                segmentPaths.Add(trPath);
                totalSeconds += TransitionDurationSeconds;
            }
        }

        // 3. Instant zero-reencode stream copy concat + silent AAC audio track for Moonfin/ExoPlayer
        await ConcatSegmentsWithAudioAsync(ffmpegPath, segmentPaths, totalSeconds, slidesDir, outputMp4Path, cancellationToken).ConfigureAwait(false);
    }

    private async Task EncodeSlideSegment30FpsAsync(
        string ffmpegPath,
        string bgPath,
        string fgInput,
        bool fgIsSequence,
        double durationSeconds,
        double motionPhaseSeconds,
        bool fadeIn,
        bool fadeOut,
        string outputSegPath,
        CancellationToken cancellationToken)
    {
        var durStr = durationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var phaseStr = motionPhaseSeconds.ToString("0.###", CultureInfo.InvariantCulture);

        var fgArgs = fgIsSequence
            ? $"-framerate {TargetFps} -i \"{fgInput}\""
            : $"-loop 1 -framerate {TargetFps} -t {durStr} -i \"{fgInput}\"";

        var postFilters = new StringBuilder("format=yuv420p");
        if (fadeIn)
        {
            postFilters.Append(",fade=t=in:st=0:d=0.35");
        }

        if (fadeOut)
        {
            var fadeStart = Math.Max(0.0, durationSeconds - 0.45).ToString("0.###", CultureInfo.InvariantCulture);
            postFilters.Append($",fade=t=out:st={fadeStart}:d=0.45");
        }

        var filterComplex =
            $"[0:v]crop=w={SlideWidth}:h={SlideHeight}:x=(iw-{SlideWidth})/2+(iw-{SlideWidth})*0.44*sin((t+{phaseStr})*0.58):y=(ih-{SlideHeight})/2+(ih-{SlideHeight})*0.44*cos((t+{phaseStr})*0.44)[bg];" +
            $"[bg][1:v]overlay=0:0:eof_action=repeat:shortest=1,{postFilters}[vout]";

        var args =
            $"-y -threads 2 -loop 1 -framerate {TargetFps} -t {durStr} -i \"{bgPath}\" " +
            $"{fgArgs} " +
            $"-filter_complex \"{filterComplex}\" -map \"[vout]\" " +
            $"-c:v libx264 -preset veryfast -crf 20 -profile:v high -level 4.1 -pix_fmt yuv420p " +
            $"-r {TargetFps} -video_track_timescale 30000 -an \"{outputSegPath}\"";

        var (exitCode, stderr) = await RunFfmpegAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || !File.Exists(outputSegPath))
        {
            _logger.LogError("FFmpeg 30fps slide segment failed (exit {Code}): {Stderr}", exitCode, stderr);
            throw new InvalidOperationException($"FFmpeg slide segment failed with exit code {exitCode}.");
        }
    }

    private async Task EncodeTransitionSegment30FpsAsync(
        string ffmpegPath,
        string prevBgPath,
        string prevFgPath,
        double prevPhaseSeconds,
        string nextBgPath,
        string nextFgPath,
        double nextPhaseSeconds,
        string transitionName,
        string outputSegPath,
        CancellationToken cancellationToken)
    {
        var durStr = TransitionDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var pPrev = prevPhaseSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var pNext = nextPhaseSeconds.ToString("0.###", CultureInfo.InvariantCulture);

        var filterComplex =
            $"[0:v]crop=w={SlideWidth}:h={SlideHeight}:x=(iw-{SlideWidth})/2+(iw-{SlideWidth})*0.44*sin((t+{pPrev})*0.58):y=(ih-{SlideHeight})/2+(ih-{SlideHeight})*0.44*cos((t+{pPrev})*0.44)[bgA];" +
            $"[bgA][1:v]overlay=0:0:shortest=1,format=yuv420p,fps={TargetFps},settb=AVTB[a];" +
            $"[2:v]crop=w={SlideWidth}:h={SlideHeight}:x=(iw-{SlideWidth})/2+(iw-{SlideWidth})*0.44*sin((t+{pNext})*0.58):y=(ih-{SlideHeight})/2+(ih-{SlideHeight})*0.44*cos((t+{pNext})*0.44)[bgB];" +
            $"[bgB][3:v]overlay=0:0:shortest=1,format=yuv420p,fps={TargetFps},settb=AVTB[b];" +
            $"[a][b]xfade=transition={transitionName}:duration={durStr}:offset=0,format=yuv420p[vout]";

        var args =
            $"-y -threads 2 " +
            $"-loop 1 -framerate {TargetFps} -t {durStr} -i \"{prevBgPath}\" " +
            $"-loop 1 -framerate {TargetFps} -t {durStr} -i \"{prevFgPath}\" " +
            $"-loop 1 -framerate {TargetFps} -t {durStr} -i \"{nextBgPath}\" " +
            $"-loop 1 -framerate {TargetFps} -t {durStr} -i \"{nextFgPath}\" " +
            $"-filter_complex \"{filterComplex}\" -map \"[vout]\" " +
            $"-c:v libx264 -preset veryfast -crf 20 -profile:v high -level 4.1 -pix_fmt yuv420p " +
            $"-r {TargetFps} -video_track_timescale 30000 -an \"{outputSegPath}\"";

        var (exitCode, stderr) = await RunFfmpegAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || !File.Exists(outputSegPath))
        {
            _logger.LogError("FFmpeg 30fps transition segment ({Style}) failed (exit {Code}): {Stderr}", transitionName, exitCode, stderr);
            throw new InvalidOperationException($"FFmpeg transition segment failed with exit code {exitCode}.");
        }
    }

    private async Task ConcatSegmentsWithAudioAsync(
        string ffmpegPath,
        List<string> segmentPaths,
        double totalSeconds,
        string slidesDir,
        string outputMp4Path,
        CancellationToken cancellationToken)
    {
        var listPath = System.IO.Path.Combine(slidesDir, "segments.txt");
        var sb = new StringBuilder();
        foreach (var seg in segmentPaths)
        {
            sb.AppendLine($"file '{EscapeConcatPath(seg)}'");
        }

        await File.WriteAllTextAsync(listPath, sb.ToString(), cancellationToken).ConfigureAwait(false);

        var tempOutput = outputMp4Path + ".tmp.mp4";
        if (File.Exists(tempOutput))
        {
            File.Delete(tempOutput);
        }

        var args = string.Format(
            CultureInfo.InvariantCulture,
            "-y -threads 2 -f concat -safe 0 -i \"{0}\" " +
            "-f lavfi -t {1:0.###} -i anullsrc=channel_layout=stereo:sample_rate=48000 " +
            "-c:v copy -c:a aac -b:a 128k -shortest -movflags +faststart \"{2}\"",
            listPath,
            totalSeconds,
            tempOutput);

        var (exitCode, stderr) = await RunFfmpegAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || !File.Exists(tempOutput))
        {
            _logger.LogError("FFmpeg final concat failed (exit {Code}): {Stderr}", exitCode, stderr);
            throw new InvalidOperationException($"FFmpeg concat failed with exit code {exitCode}.");
        }

        File.Move(tempOutput, outputMp4Path, overwrite: true);
    }

    private Image<Rgba32> CreateOversizedSlideBackground(string slideKey, WrappedThemeSettings theme)
    {
        var (defaultStart, defaultEnd, defaultAccent) = GetSlideDefaultColors(slideKey);
        var style = (theme.BackgroundStyle ?? "per_slide").Trim().ToLowerInvariant();
        var userAccent = ParseColorOrDefault(theme.AccentColor, defaultAccent);

        if (style == "art_mix" || ArtisticBackdropFiles.ContainsKey(style))
        {
            string artKey = style;
            Color artAccent = userAccent;
            if (style == "art_mix")
            {
                if (ArtisticMixBySlide.TryGetValue(slideKey, out var mix))
                {
                    artKey = mix.ArtKey;
                    artAccent = Color.ParseHex(mix.AccentHex);
                }
                else
                {
                    artKey = "art_aurora";
                }
            }

            var master = GetOrLoadBackdrop(artKey);
            if (master is not null)
            {
                Image<Rgba32> resized;
                lock (master)
                {
                    resized = master.Clone(ctx => ctx.Resize(new ResizeOptions
                    {
                        Size = new Size(MotionBgWidth, MotionBgHeight),
                        Mode = ResizeMode.Crop
                    }));
                }

                if (theme.ShowAccentGlow)
                {
                    DrawAmbientAuras(resized, artAccent, Color.ParseHex("#38BDF8"), 1.0);
                }

                return resized;
            }
        }

        Image<Rgba32> img;
        Color resolvedAccent;
        if (style == "solid")
        {
            var bg = ParseColorOrDefault(theme.BackgroundColorStart, defaultStart);
            var bgShift = ShiftColorBrightness(bg, 1.24f);
            img = CreateAnimatedGradientBackground(MotionBgWidth, MotionBgHeight, bg, bgShift, 0.8);
            resolvedAccent = userAccent;
        }
        else if (style == "gradient")
        {
            var c1 = ParseColorOrDefault(theme.BackgroundColorStart, defaultStart);
            var c2 = ParseColorOrDefault(theme.BackgroundColorEnd, defaultEnd);
            img = CreateAnimatedGradientBackground(MotionBgWidth, MotionBgHeight, c1, c2, 0.8);
            resolvedAccent = userAccent;
        }
        else
        {
            img = CreateAnimatedGradientBackground(MotionBgWidth, MotionBgHeight, defaultStart, defaultEnd, 0.8);
            resolvedAccent = defaultAccent;
        }

        if (theme.ShowAccentGlow)
        {
            DrawAmbientAuras(img, resolvedAccent, Color.ParseHex("#38BDF8"), 1.0);
        }
        else
        {
            DrawSubtleAmbientWave(img, resolvedAccent, 1.0);
        }

        return img;
    }

    private static (Color Start, Color End, Color Accent) GetSlideDefaultColors(string slideKey)
    {
        return slideKey.ToLowerInvariant() switch
        {
            WrappedCardKeys.Intro => (Color.ParseHex("#0B0F1A"), Color.ParseHex("#3B0764"), Color.ParseHex("#C084FC")),
            WrappedCardKeys.Overview => (Color.ParseHex("#091526"), Color.ParseHex("#134E4A"), Color.ParseHex("#2DD4BF")),
            WrappedCardKeys.TopShows => (Color.ParseHex("#0F172A"), Color.ParseHex("#311042"), Color.ParseHex("#A855F7")),
            WrappedCardKeys.TopMovies => (Color.ParseHex("#0D1B2A"), Color.ParseHex("#1B3A4B"), Color.ParseHex("#06B6D4")),
            WrappedCardKeys.TopGenres => (Color.ParseHex("#1A1025"), Color.ParseHex("#4A154B"), Color.ParseHex("#EC4899")),
            WrappedCardKeys.Habits => (Color.ParseHex("#1E1B4B"), Color.ParseHex("#312E81"), Color.ParseHex("#F472B6")),
            WrappedCardKeys.Outro => (Color.ParseHex("#0B0F1A"), Color.ParseHex("#1E1B4B"), Color.ParseHex("#C084FC")),
            _ => (Color.ParseHex("#0F172A"), Color.ParseHex("#1E293B"), Color.ParseHex("#A855F7"))
        };
    }

    private Image<Rgba32> RenderSingleSlideImage(
        UserWrappedStats stats,
        string slideKey,
        WrappedThemeSettings theme,
        float animProgress,
        double timeSec = 0.0,
        Image<Rgba32>? userAvatar = null,
        bool transparentBackground = false)
    {
        return slideKey.ToLowerInvariant() switch
        {
            WrappedCardKeys.Intro => RenderIntroSlide(stats, theme, animProgress, timeSec, userAvatar, transparentBackground),
            WrappedCardKeys.Overview => RenderOverviewSlide(stats, theme, animProgress, timeSec, transparentBackground),
            WrappedCardKeys.TopShows => RenderRankedSlide(
                $"YOUR TOP SHOWS OF {stats.Year}",
                "The series you couldn't stop watching",
                stats.TopShows,
                item => $"{item.Count} ep{(item.Count == 1 ? "" : "s")}  •  {UserWrappedStats.FormatDuration(item.WatchTimeMs)}",
                Color.ParseHex("#0F172A"),
                Color.ParseHex("#311042"),
                Color.ParseHex("#A855F7"),
                theme,
                animProgress,
                timeSec,
                transparentBackground),
            WrappedCardKeys.TopMovies => RenderRankedSlide(
                $"YOUR TOP MOVIES OF {stats.Year}",
                "Feature films that defined your year",
                stats.TopMovies,
                item => $"{item.Count} play{(item.Count == 1 ? "" : "s")}  •  {UserWrappedStats.FormatDuration(item.WatchTimeMs)}",
                Color.ParseHex("#0D1B2A"),
                Color.ParseHex("#1B3A4B"),
                Color.ParseHex("#06B6D4"),
                theme,
                animProgress,
                timeSec,
                transparentBackground),
            WrappedCardKeys.TopGenres => RenderGenresPieSlide(stats, theme, animProgress, timeSec, transparentBackground),
            WrappedCardKeys.Habits => RenderHabitsSlide(stats, theme, animProgress, timeSec, transparentBackground),
            WrappedCardKeys.Outro => RenderOutroSlide(stats, theme, animProgress, timeSec, userAvatar, transparentBackground),
            _ => RenderEmptySlide(stats, theme, animProgress, timeSec, transparentBackground)
        };
    }

    private (FontFamily Regular, FontFamily Bold) ResolveFonts(WrappedThemeSettings theme)
    {
        if (!string.IsNullOrWhiteSpace(theme.FontFamily) && _fontPairs.TryGetValue(theme.FontFamily.Trim(), out var pair))
        {
            return pair;
        }

        return _fontPairs["Roboto"];
    }

    private static Color ParseColorOrDefault(string? hex, Color fallback)
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParseHex(hex.Trim(), out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static Color WithAlpha(Color color, float alpha)
    {
        var p = color.ToPixel<Rgba32>();
        var a = (byte)Math.Clamp((int)Math.Round(p.A * Math.Clamp(alpha, 0f, 1f)), 0, 255);
        return Color.FromRgba(p.R, p.G, p.B, a);
    }

    private static float EaseOutCubic(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        var inv = 1f - t;
        return 1f - (inv * inv * inv);
    }

    private static float Stagger(float globalProgress, float start, float duration)
    {
        if (globalProgress <= start) return 0f;
        if (globalProgress >= start + duration) return 1f;
        return EaseOutCubic((globalProgress - start) / duration);
    }

    private static IPath BuildRoundedRectPath(float x, float y, float width, float height, float radius)
    {
        radius = Math.Min(radius, Math.Min(width, height) / 2f);
        var pb = new PathBuilder();
        pb.MoveTo(new PointF(x + radius, y));
        pb.LineTo(new PointF(x + width - radius, y));
        pb.AddArc(new PointF(x + width - radius, y + radius), radius, radius, 0, -90, 90);
        pb.LineTo(new PointF(x + width, y + height - radius));
        pb.AddArc(new PointF(x + width - radius, y + height - radius), radius, radius, 0, 0, 90);
        pb.LineTo(new PointF(x + radius, y + height));
        pb.AddArc(new PointF(x + radius, y + height - radius), radius, radius, 0, 90, 90);
        pb.LineTo(new PointF(x, y + radius));
        pb.AddArc(new PointF(x + radius, y + radius), radius, radius, 0, 180, 90);
        pb.CloseFigure();
        return pb.Build();
    }

    private static void DrawGlassCard(
        IImageProcessingContext ctx,
        float x,
        float y,
        float width,
        float height,
        float radius,
        float alpha = 1f)
    {
        if (alpha <= 0.01f) return;
        var path = BuildRoundedRectPath(x, y, width, height, radius);
        ctx.Fill(Color.FromRgba(15, 23, 42, (byte)(165 * alpha)), path);
        ctx.Draw(Color.FromRgba(255, 255, 255, (byte)(44 * alpha)), 2f, path);
    }

    private Image<Rgba32> CreateSlideBackground(
        int width,
        int height,
        WrappedThemeSettings theme,
        Color defaultStart,
        Color defaultEnd,
        Color defaultAccent,
        double timeSec,
        out Color resolvedAccent,
        string slideKey = WrappedCardKeys.Intro,
        bool transparentBackground = false)
    {
        var style = (theme.BackgroundStyle ?? "per_slide").Trim().ToLowerInvariant();
        var userAccent = ParseColorOrDefault(theme.AccentColor, defaultAccent);

        if (transparentBackground)
        {
            if (style == "art_mix" && ArtisticMixBySlide.TryGetValue(slideKey, out var mixAccent))
            {
                resolvedAccent = Color.ParseHex(mixAccent.AccentHex);
            }
            else if (style == "per_slide")
            {
                resolvedAccent = defaultAccent;
            }
            else
            {
                resolvedAccent = userAccent;
            }

            return new Image<Rgba32>(width, height, Color.Transparent.ToPixel<Rgba32>());
        }

        // Artistic image-backed backgrounds with continuous Ken Burns slow pan + breathing zoom
        if (style == "art_mix" || ArtisticBackdropFiles.ContainsKey(style))
        {
            string artKey = style;
            Color artAccent = userAccent;
            if (style == "art_mix")
            {
                if (ArtisticMixBySlide.TryGetValue(slideKey, out var mix))
                {
                    artKey = mix.ArtKey;
                    artAccent = Color.ParseHex(mix.AccentHex);
                }
                else
                {
                    artKey = "art_aurora";
                }
            }

            var artImg = CreateArtisticAnimatedBackground(artKey, width, height, timeSec);
            if (artImg is not null)
            {
                resolvedAccent = artAccent;
                if (theme.ShowAccentGlow)
                {
                    DrawAmbientAuras(artImg, resolvedAccent, Color.ParseHex("#38BDF8"), timeSec);
                }

                return artImg;
            }
        }

        Image<Rgba32> img;
        if (style == "solid")
        {
            var bg = ParseColorOrDefault(theme.BackgroundColorStart, defaultStart);
            var bgShift = ShiftColorBrightness(bg, 1.18f);
            img = CreateAnimatedGradientBackground(width, height, bg, bgShift, timeSec);
            resolvedAccent = userAccent;
        }
        else if (style == "gradient")
        {
            var c1 = ParseColorOrDefault(theme.BackgroundColorStart, defaultStart);
            var c2 = ParseColorOrDefault(theme.BackgroundColorEnd, defaultEnd);
            img = CreateAnimatedGradientBackground(width, height, c1, c2, timeSec);
            resolvedAccent = userAccent;
        }
        else
        {
            img = CreateAnimatedGradientBackground(width, height, defaultStart, defaultEnd, timeSec);
            resolvedAccent = defaultAccent;
        }

        if (theme.ShowAccentGlow)
        {
            DrawAmbientAuras(img, resolvedAccent, Color.ParseHex("#38BDF8"), timeSec);
        }
        else
        {
            DrawSubtleAmbientWave(img, resolvedAccent, timeSec);
        }

        return img;
    }

    private Image<Rgba32>? CreateArtisticAnimatedBackground(string artKey, int targetWidth, int targetHeight, double timeSec)
    {
        var master = GetOrLoadBackdrop(artKey);
        if (master is null)
        {
            return null;
        }

        // Smooth continuous Ken Burns figure-8 drift + subtle breathing zoom inside the oversized master
        float t = (float)timeSec;
        float zoom = 1.05f + (MathF.Sin(t * 0.45f) * 0.035f); // 1.015x .. 1.085x

        double targetAspect = targetWidth / (double)targetHeight;
        double masterAspect = master.Width / (double)master.Height;

        int maxCropW;
        int maxCropH;
        if (masterAspect > targetAspect)
        {
            maxCropH = master.Height;
            maxCropW = (int)Math.Round(maxCropH * targetAspect);
        }
        else
        {
            maxCropW = master.Width;
            maxCropH = (int)Math.Round(maxCropW / targetAspect);
        }

        int cropW = Math.Clamp((int)Math.Round(maxCropW / zoom), 64, master.Width);
        int cropH = Math.Clamp((int)Math.Round(maxCropH / zoom), 64, master.Height);

        int slackX = Math.Max(0, master.Width - cropW);
        int slackY = Math.Max(0, master.Height - cropH);

        float panX = 0.5f + (MathF.Sin(t * 0.42f) * 0.45f);
        float panY = 0.5f + (MathF.Cos(t * 0.34f) * 0.45f);

        int cropX = Math.Clamp((int)Math.Round(slackX * panX), 0, slackX);
        int cropY = Math.Clamp((int)Math.Round(slackY * panY), 0, slackY);

        var cropRect = new Rectangle(cropX, cropY, cropW, cropH);
        var frame = master.Clone(ctx => ctx.Crop(cropRect).Resize(targetWidth, targetHeight));
        return frame;
    }

    private Image<Rgba32>? GetOrLoadBackdrop(string artKey)
    {
        if (!ArtisticBackdropFiles.TryGetValue(artKey, out var fileName))
        {
            return null;
        }

        return _backdropCache.GetOrAdd(artKey, _ =>
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resName = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

            if (resName is null)
            {
                return new Image<Rgba32>(2160, 1215, Color.ParseHex("#0B0F1A").ToPixel<Rgba32>());
            }

            using var stream = assembly.GetManifestResourceStream(resName);
            if (stream is null)
            {
                return new Image<Rgba32>(2160, 1215, Color.ParseHex("#0B0F1A").ToPixel<Rgba32>());
            }

            var loaded = Image.Load<Rgba32>(stream);
            if (loaded.Width != 2160 || loaded.Height != 1215)
            {
                loaded.Mutate(ctx => ctx.Resize(new ResizeOptions
                {
                    Size = new Size(2160, 1215),
                    Mode = ResizeMode.Crop
                }));
            }

            return loaded;
        });
    }

    private static Color ShiftColorBrightness(Color color, float factor)
    {
        var p = color.ToPixel<Rgba32>();
        byte r = (byte)Math.Clamp((int)Math.Round((p.R + 8) * factor), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round((p.G + 8) * factor), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round((p.B + 8) * factor), 0, 255);
        return Color.FromRgba(r, g, b, p.A);
    }

    private static void DrawSubtleAmbientWave(Image<Rgba32> img, Color accent, double timeSec)
    {
        var p = accent.ToPixel<Rgba32>();
        float t = (float)timeSec;
        float x = (img.Width * 0.50f) + (MathF.Sin(t * 0.65f) * img.Width * 0.30f);
        float y = (img.Height * 0.50f) + (MathF.Cos(t * 0.50f) * img.Height * 0.25f);
        img.Mutate(ctx => ctx.Fill(Color.FromRgba(p.R, p.G, p.B, 14), new EllipsePolygon(x, y, img.Width * 0.38f)));
    }

    private Image<Rgba32> RenderIntroSlide(UserWrappedStats stats, WrappedThemeSettings theme, float p, double timeSec, Image<Rgba32>? userAvatar = null, bool transparentBackground = false)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#E2E8F0"));
        var defaultAccent = ParseColorOrDefault(theme.AccentColor, Color.ParseHex("#C084FC"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#0B0F1A"), Color.ParseHex("#3B0764"), defaultAccent, timeSec, out var accent, WrappedCardKeys.Intro, transparentBackground);

        var pAvatar = Stagger(p, 0.00f, 0.45f);
        var pBadge = Stagger(p, 0.08f, 0.45f);
        var pYear = Stagger(p, 0.16f, 0.55f);
        var pGreet = Stagger(p, 0.36f, 0.50f);
        var pFooter = Stagger(p, 0.55f, 0.45f);

        img.Mutate(ctx =>
        {
            // User profile picture (circular avatar with glowing accent ring)
            if (pAvatar > 0.01f)
            {
                var avatarY = 172f + ((1f - pAvatar) * 32f);
                DrawUserAvatar(ctx, userAvatar, stats.Username, bold, SlideWidth / 2f, avatarY, 168, accent, textColor, pAvatar);
            }

            // Pill badge
            if (pBadge > 0.01f)
            {
                var pillY = 315f + ((1f - pBadge) * 32f);
                var pill = BuildRoundedRectPath((SlideWidth - 460f) / 2f, pillY - 30f, 460f, 60f, 30f);
                ctx.Fill(WithAlpha(accent, 0.22f * pBadge), pill);
                ctx.Draw(WithAlpha(accent, 0.65f * pBadge), 2f, pill);
                DrawCenteredText(ctx, "JELLYFIN WRAPPED", bold.CreateFont(30), WithAlpha(accent, pBadge), pillY);
            }

            if (pYear > 0.01f)
            {
                var yearSize = 185f + (25f * pYear);
                var yearY = 515f + ((1f - pYear) * 55f);
                DrawCenteredText(ctx, stats.Year.ToString(CultureInfo.InvariantCulture), bold.CreateFont(yearSize), WithAlpha(textColor, pYear), yearY);
            }

            if (pGreet > 0.01f)
            {
                var greetY = 725f + ((1f - pGreet) * 40f);
                DrawCenteredText(ctx, $"Hey {stats.Username}, ready to relive your year?", regular.CreateFont(46), WithAlpha(subColor, pGreet), greetY);
            }

            if (pFooter > 0.01f)
            {
                DrawCenteredText(ctx, "Powered by Tracearr", regular.CreateFont(26), WithAlpha(subColor, 0.75f * pFooter), SlideHeight * 0.88f);
            }
        });

        return img;
    }

    private Image<Rgba32> RenderEmptySlide(UserWrappedStats stats, WrappedThemeSettings theme, float p, double timeSec, bool transparentBackground = false)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#94A3B8"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#0F172A"), Color.ParseHex("#1E293B"), Color.ParseHex("#A855F7"), timeSec, out _, "empty", transparentBackground);

        var t = EaseOutCubic(p);
        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, $"No {stats.Year} watch history found yet", bold.CreateFont(64), WithAlpha(textColor, t), (SlideHeight * 0.42f) + ((1f - t) * 35f));
            DrawCenteredText(ctx, "Start watching on Jellyfin and check back soon!", regular.CreateFont(38), WithAlpha(subColor, t), (SlideHeight * 0.55f) + ((1f - t) * 25f));
        });
        return img;
    }

    private Image<Rgba32> RenderOverviewSlide(UserWrappedStats stats, WrappedThemeSettings theme, float p, double timeSec, bool transparentBackground = false)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#091526"), Color.ParseHex("#134E4A"), Color.ParseHex("#2DD4BF"), timeSec, out var accent, WrappedCardKeys.Overview, transparentBackground);

        var isPerSlide = string.Equals(theme.BackgroundStyle, "per_slide", StringComparison.OrdinalIgnoreCase);
        var card1Accent = isPerSlide ? Color.ParseHex("#2DD4BF") : accent;
        var card2Accent = isPerSlide ? Color.ParseHex("#38BDF8") : accent;
        var card3Accent = isPerSlide ? Color.ParseHex("#A855F7") : accent;

        var pHero = Stagger(p, 0.00f, 0.65f);
        var pC1 = Stagger(p, 0.20f, 0.55f);
        var pC2 = Stagger(p, 0.34f, 0.55f);
        var pC3 = Stagger(p, 0.48f, 0.52f);

        var displayHours = stats.TotalHours * pHero;
        var displayPlays = (int)Math.Round(stats.TotalPlays * pC1);
        var displayMovies = (int)Math.Round(stats.MoviesWatched * pC2);
        var displayEpisodes = (int)Math.Round(stats.EpisodesWatched * pC3);

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, "TOTAL TIME WATCHED", bold.CreateFont(32), WithAlpha(accent, Math.Min(1f, pHero * 1.4f)), 110 + ((1f - pHero) * 20f));
            DrawCenteredText(ctx, $"{displayHours:N1} HOURS", bold.CreateFont(144), WithAlpha(textColor, Math.Min(1f, pHero * 1.3f)), 255 + ((1f - pHero) * 35f));
            DrawCenteredText(ctx, UserWrappedStats.FormatDuration((long)(stats.TotalWatchTimeMs * pHero)), regular.CreateFont(38), WithAlpha(subColor, pHero), 375);

            // Server watch-time rank badge
            if (stats.ServerWatchTimeRank > 0 && stats.TotalRankedUsers > 0 && pHero > 0.05f)
            {
                var rankLabel = $"RANK #{stats.ServerWatchTimeRank} OF {stats.TotalRankedUsers} ON THE SERVER";
                float pillW = 640f;
                float pillY = 468f + ((1f - pHero) * 22f);
                var pill = BuildRoundedRectPath((SlideWidth - pillW) / 2f, pillY - 30f, pillW, 60f, 30f);
                ctx.Fill(WithAlpha(accent, 0.24f * pHero), pill);
                ctx.Draw(WithAlpha(accent, 0.75f * pHero), 2f, pill);
                DrawCenteredText(ctx, rankLabel, bold.CreateFont(28), WithAlpha(textColor, pHero), pillY);
            }

            DrawGlassStatCard(ctx, bold, regular, 180, 580 + ((1f - pC1) * 70f), 480, 315, displayPlays.ToString("N0", CultureInfo.InvariantCulture), "TOTAL PLAYS", card1Accent, textColor, subColor, pC1);
            DrawGlassStatCard(ctx, bold, regular, 720, 580 + ((1f - pC2) * 70f), 480, 315, displayMovies.ToString("N0", CultureInfo.InvariantCulture), $"MOVIES ({stats.UniqueMovies} unique)", card2Accent, textColor, subColor, pC2);
            DrawGlassStatCard(ctx, bold, regular, 1260, 580 + ((1f - pC3) * 70f), 480, 315, displayEpisodes.ToString("N0", CultureInfo.InvariantCulture), $"EPISODES ({stats.UniqueShows} shows)", card3Accent, textColor, subColor, pC3);
        });

        return img;
    }

    private Image<Rgba32> RenderRankedSlide(
        string title,
        string subtitle,
        List<RankedStatItem> items,
        Func<RankedStatItem, string> metricFormatter,
        Color bgStart,
        Color bgEnd,
        Color defaultAccent,
        WrappedThemeSettings theme,
        float p,
        double timeSec,
        bool transparentBackground = false)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var slideKeyForBg = title.Contains("MOVIE", StringComparison.OrdinalIgnoreCase) ? WrappedCardKeys.TopMovies : WrappedCardKeys.TopShows;
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, bgStart, bgEnd, defaultAccent, timeSec, out var accent, slideKeyForBg, transparentBackground);

        var maxMetric = items.Count > 0 ? Math.Max(1L, items.Max(x => x.WatchTimeMs > 0 ? x.WatchTimeMs : x.Count)) : 1L;
        var pHeader = Stagger(p, 0.00f, 0.35f);

        img.Mutate(ctx =>
        {
            ctx.DrawText(title, bold.CreateFont(56), WithAlpha(textColor, pHeader), new PointF(140, 95 + ((1f - pHeader) * 24f)));
            ctx.DrawText(subtitle, regular.CreateFont(31), WithAlpha(subColor, pHeader), new PointF(140, 170 + ((1f - pHeader) * 20f)));

            if (items.Count == 0)
            {
                DrawCenteredText(ctx, "No items recorded for this category yet.", regular.CreateFont(42), subColor, SlideHeight * 0.52f);
                return;
            }

            float baseY = 270;
            for (int i = 0; i < items.Count && i < 5; i++)
            {
                var rowP = Stagger(p, 0.08f + (i * 0.11f), 0.48f);
                if (rowP <= 0.01f) continue;

                var item = items[i];
                var metricVal = item.WatchTimeMs > 0 ? item.WatchTimeMs : item.Count;
                var targetRatio = Math.Clamp((float)metricVal / maxMetric, 0.12f, 1.0f);
                var barP = Stagger(p, 0.18f + (i * 0.11f), 0.45f);
                var currentRatio = targetRatio * barP;

                float xOffset = (1f - rowP) * 90f;
                float y = baseY + (i * 150) + ((1f - rowP) * 22f);

                // Frosted glass rounded card
                DrawGlassCard(ctx, 140 + xOffset, y, 1640, 128, 22f, rowP);

                // Rounded rank pill
                var badgePath = BuildRoundedRectPath(162 + xOffset, y + 22, 82, 84, 18f);
                ctx.Fill(WithAlpha(accent, rowP), badgePath);

                var rankOpts = new RichTextOptions(bold.CreateFont(38))
                {
                    Origin = new PointF(203 + xOffset, y + 64),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                ctx.DrawText(rankOpts, $"#{i + 1}", WithAlpha(Color.White, rowP));

                ctx.DrawText(Truncate(item.Name, 52), bold.CreateFont(37), WithAlpha(textColor, rowP), new PointF(272 + xOffset, y + 20));
                ctx.DrawText(metricFormatter(item), regular.CreateFont(25), WithAlpha(subColor, rowP), new PointF(272 + xOffset, y + 68));

                // Smooth rounded progress bar track & animated fill
                const float barMaxWidth = 1470f;
                var trackPath = BuildRoundedRectPath(272 + xOffset, y + 106, barMaxWidth, 9, 4.5f);
                ctx.Fill(Color.FromRgba(255, 255, 255, (byte)(30 * rowP)), trackPath);

                var fillW = Math.Max(10f, barMaxWidth * currentRatio);
                if (barP > 0.02f)
                {
                    var fillPath = BuildRoundedRectPath(272 + xOffset, y + 106, fillW, 9, 4.5f);
                    ctx.Fill(WithAlpha(accent, rowP), fillPath);
                }
            }
        });

        return img;
    }

    private Image<Rgba32> RenderGenresPieSlide(UserWrappedStats stats, WrappedThemeSettings theme, float p, double timeSec, bool transparentBackground = false)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#1A1025"), Color.ParseHex("#4A154B"), Color.ParseHex("#EC4899"), timeSec, out var accent, WrappedCardKeys.TopGenres, transparentBackground);

        var sliceColors = new[]
        {
            Color.ParseHex("#EC4899"),
            Color.ParseHex("#A855F7"),
            Color.ParseHex("#38BDF8"),
            Color.ParseHex("#2DD4BF"),
            Color.ParseHex("#F59E0B"),
            Color.ParseHex("#6366F1")
        };

        var pHeader = Stagger(p, 0.00f, 0.35f);
        var pPie = Stagger(p, 0.08f, 0.72f);

        img.Mutate(ctx =>
        {
            ctx.DrawText("YOUR TOP GENRES", bold.CreateFont(56), WithAlpha(textColor, pHeader), new PointF(140, 95 + ((1f - pHeader) * 24f)));
            ctx.DrawText($"Your {stats.Year} genre breakdown", regular.CreateFont(31), WithAlpha(subColor, pHeader), new PointF(140, 170 + ((1f - pHeader) * 20f)));

            var genres = stats.TopGenres.Where(g => g.Count > 0).Take(5).ToList();
            if (genres.Count == 0)
            {
                DrawCenteredText(ctx, "No genre data recorded yet.", regular.CreateFont(42), subColor, SlideHeight * 0.52f);
                return;
            }

            double totalCount = genres.Sum(g => g.Count);
            var center = new PointF(540f, 610f);
            float radius = 310f;

            // Soft glass halo behind pie chart
            DrawGlassCard(ctx, 160, 260, 760, 700, 32f, Math.Min(1f, pPie * 1.4f));

            // Animated clockwise pie sweep (0..360 * pPie)
            float maxSweepTotal = 360f * pPie;
            float currentStart = -90f;
            float sweptSoFar = 0f;

            for (int i = 0; i < genres.Count; i++)
            {
                float fullSweep = (float)((genres[i].Count / totalCount) * 360.0);
                float remaining = maxSweepTotal - sweptSoFar;
                if (remaining <= 0.5f) break;

                float drawSweep = Math.Min(fullSweep, remaining);
                var sliceColor = sliceColors[i % sliceColors.Length];

                if (drawSweep >= 359.5f)
                {
                    ctx.Fill(sliceColor, new EllipsePolygon(center, radius));
                }
                else
                {
                    var wedge = BuildPieWedgePath(center, radius, currentStart, drawSweep);
                    ctx.Fill(sliceColor, wedge);
                    ctx.Draw(Color.FromRgba(15, 23, 42, 210), 3f, wedge);
                }

                currentStart += fullSweep;
                sweptSoFar += drawSweep;
            }

            // Frosted glass legend card on the right
            DrawGlassCard(ctx, 970, 260, 810, 700, 32f, Math.Min(1f, pHeader * 1.4f));
            ctx.DrawText("GENRE SHARE", bold.CreateFont(28), WithAlpha(accent, pHeader), new PointF(1025, 305));

            float rowY = 375f;
            for (int i = 0; i < genres.Count; i++)
            {
                var rowP = Stagger(p, 0.14f + (i * 0.10f), 0.45f);
                if (rowP <= 0.01f) continue;

                var g = genres[i];
                var pct = (g.Count / totalCount) * 100.0;
                var swatchColor = sliceColors[i % sliceColors.Length];
                float yOff = (1f - rowP) * 24f;

                var swatch = BuildRoundedRectPath(1025, rowY + yOff + 8, 34, 34, 10f);
                ctx.Fill(WithAlpha(swatchColor, rowP), swatch);

                ctx.DrawText(Truncate(g.Name, 24), bold.CreateFont(36), WithAlpha(textColor, rowP), new PointF(1082, rowY + yOff));
                ctx.DrawText($"{g.Count:N0} plays", regular.CreateFont(24), WithAlpha(subColor, rowP), new PointF(1082, rowY + yOff + 46));

                var pctOpts = new RichTextOptions(bold.CreateFont(40))
                {
                    Origin = new PointF(1725, rowY + yOff + 28),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                ctx.DrawText(pctOpts, $"{pct:0.#}%", WithAlpha(swatchColor, rowP));

                rowY += 108f;
            }
        });

        return img;
    }

    private static IPath BuildPieWedgePath(PointF center, float radius, float startDeg, float sweepDeg)
    {
        var pb = new PathBuilder();
        double startRad = startDeg * (Math.PI / 180.0);
        var startPt = new PointF(
            center.X + (float)(Math.Cos(startRad) * radius),
            center.Y + (float)(Math.Sin(startRad) * radius));

        pb.MoveTo(center);
        pb.LineTo(startPt);
        pb.AddArc(center, radius, radius, 0f, startDeg, sweepDeg);
        pb.CloseFigure();
        return pb.Build();
    }

    private Image<Rgba32> RenderHabitsSlide(UserWrappedStats stats, WrappedThemeSettings theme, float p, double timeSec, bool transparentBackground = false)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#1E1B4B"), Color.ParseHex("#312E81"), Color.ParseHex("#F472B6"), timeSec, out var accent, WrappedCardKeys.Habits, transparentBackground);

        var isPerSlide = string.Equals(theme.BackgroundStyle, "per_slide", StringComparison.OrdinalIgnoreCase);
        var pHeader = Stagger(p, 0.00f, 0.35f);
        var p1 = Stagger(p, 0.10f, 0.58f);
        var p2 = Stagger(p, 0.22f, 0.50f);
        var p3 = Stagger(p, 0.34f, 0.50f);
        var p4 = Stagger(p, 0.46f, 0.50f);

        var graphAccent = isPerSlide ? Color.ParseHex("#38BDF8") : accent;

        img.Mutate(ctx =>
        {
            ctx.DrawText("HOW YOU WATCHED", bold.CreateFont(56), WithAlpha(textColor, pHeader), new PointF(140, 95 + ((1f - pHeader) * 24f)));
            ctx.DrawText($"Your {stats.Year} streaming habits", regular.CreateFont(31), WithAlpha(subColor, pHeader), new PointF(140, 170 + ((1f - pHeader) * 20f)));

            // Top-left card: Monthly Plays Line Graph (replaces Favorite Client)
            DrawMonthlyPlaysGraphBox(
                ctx, bold, regular,
                140, 285 + ((1f - p1) * 55f), 785, 305,
                $"PLAYS BY MONTH ({stats.Year})",
                stats.MonthlyPlays,
                graphAccent, textColor, subColor, p1);

            DrawGlassHighlightBox(
                ctx, bold, regular, 985, 285 + ((1f - p2) * 55f), 785, 305,
                "BUSIEST MONTH",
                stats.MostActiveMonth ?? "—",
                stats.MostActiveMonthMs > 0 ? UserWrappedStats.FormatDuration(stats.MostActiveMonthMs) : string.Empty,
                isPerSlide ? Color.ParseHex("#A855F7") : accent, textColor, subColor, p2);

            DrawGlassHighlightBox(
                ctx, bold, regular, 140, 640 + ((1f - p3) * 55f), 785, 305,
                "FAVORITE DAY",
                stats.FavoriteDayOfWeek ?? "—",
                "Your prime watch day",
                isPerSlide ? Color.ParseHex("#F472B6") : accent, textColor, subColor, p3);

            DrawGlassHighlightBox(
                ctx, bold, regular, 985, 640 + ((1f - p4) * 55f), 785, 305,
                "BIGGEST BINGE DAY",
                stats.LongestBingeDate ?? "—",
                stats.LongestBingeMs > 0 ? UserWrappedStats.FormatDuration(stats.LongestBingeMs) : string.Empty,
                isPerSlide ? Color.ParseHex("#FBBF24") : accent, textColor, subColor, p4);
        });

        return img;
    }

    private static void DrawMonthlyPlaysGraphBox(
        IImageProcessingContext ctx,
        FontFamily bold,
        FontFamily regular,
        float x,
        float y,
        float w,
        float h,
        string title,
        int[]? monthlyPlays,
        Color accent,
        Color textColor,
        Color subColor,
        float progress)
    {
        if (progress <= 0.01f) return;
        DrawGlassCard(ctx, x, y, w, h, 26f, progress);

        var strip = BuildRoundedRectPath(x + 24f, y + 36f, 10f, h - 72f, 5f);
        ctx.Fill(WithAlpha(accent, progress), strip);

        ctx.DrawText(title, bold.CreateFont(24), WithAlpha(accent, progress), new PointF(x + 56, y + 28));

        var data = (monthlyPlays is not null && monthlyPlays.Length == 12) ? monthlyPlays : new int[12];
        int maxPlays = Math.Max(1, data.Max());

        // Peak badge on top-right of card
        var peakOpts = new RichTextOptions(regular.CreateFont(21))
        {
            Origin = new PointF(x + w - 34, y + 40),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(peakOpts, $"Peak: {data.Max():N0} plays", WithAlpha(subColor, progress));

        // Plot bounds
        float plotX = x + 64f;
        float plotY = y + 82f;
        float plotW = w - 102f;
        float plotH = h - 142f;
        float plotBottom = plotY + plotH;

        // Subtle horizontal gridlines (0%, 50%, 100%)
        for (int g = 0; g <= 2; g++)
        {
            float gy = plotY + (plotH * g / 2f);
            ctx.DrawLine(Color.FromRgba(255, 255, 255, (byte)(28 * progress)), 1.5f, new PointF(plotX, gy), new PointF(plotX + plotW, gy));
        }

        // Compute 12 month coordinates
        var points = new PointF[12];
        for (int i = 0; i < 12; i++)
        {
            float px = plotX + (plotW * i / 11f);
            float ratio = data[i] / (float)maxPlays;
            float py = plotBottom - (plotH * ratio);
            points[i] = new PointF(px, py);
        }

        // Animate drawing left-to-right across the 12 months
        int visibleCount = Math.Clamp((int)Math.Ceiling(12f * progress), 2, 12);
        var visiblePts = points[..visibleCount];

        // Soft translucent area fill under the line
        if (visiblePts.Length >= 2)
        {
            var areaPb = new PathBuilder();
            areaPb.MoveTo(new PointF(visiblePts[0].X, plotBottom));
            foreach (var pt in visiblePts)
            {
                areaPb.LineTo(pt);
            }

            areaPb.LineTo(new PointF(visiblePts[^1].X, plotBottom));
            areaPb.CloseFigure();
            ctx.Fill(WithAlpha(accent, 0.22f * progress), areaPb.Build());

            // Crisp glowing line
            ctx.DrawLine(WithAlpha(accent, progress), 4.5f, visiblePts);
        }

        // Dot markers on each month
        for (int i = 0; i < visiblePts.Length; i++)
        {
            bool isPeak = data[i] == data.Max() && data[i] > 0;
            float dotR = isPeak ? 6.5f : 4.5f;
            ctx.Fill(WithAlpha(isPeak ? textColor : accent, progress), new EllipsePolygon(visiblePts[i], dotR));
        }

        // Month labels along X-axis (J F M A M J J A S O N D)
        string[] labels = ["J", "F", "M", "A", "M", "J", "J", "A", "S", "O", "N", "D"];
        var lblFont = regular.CreateFont(19);
        for (int i = 0; i < 12; i++)
        {
            var opts = new RichTextOptions(lblFont)
            {
                Origin = new PointF(points[i].X, plotBottom + 24f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ctx.DrawText(opts, labels[i], WithAlpha(subColor, progress));
        }
    }

    private Image<Rgba32> RenderOutroSlide(UserWrappedStats stats, WrappedThemeSettings theme, float p, double timeSec, Image<Rgba32>? userAvatar = null, bool transparentBackground = false)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#E2E8F0"));
        var defaultAccent = ParseColorOrDefault(theme.AccentColor, Color.ParseHex("#C084FC"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#0B0F1A"), Color.ParseHex("#1E1B4B"), defaultAccent, timeSec, out var accent, WrappedCardKeys.Outro, transparentBackground);

        var pAvatar = Stagger(p, 0.00f, 0.45f);
        var pTitle = Stagger(p, 0.08f, 0.45f);
        var pCard = Stagger(p, 0.22f, 0.55f);
        var pSign = Stagger(p, 0.48f, 0.50f);

        img.Mutate(ctx =>
        {
            if (pAvatar > 0.01f)
            {
                var avatarY = 148f + ((1f - pAvatar) * 28f);
                DrawUserAvatar(ctx, userAvatar, stats.Username, bold, SlideWidth / 2f, avatarY, 148, accent, textColor, pAvatar);
            }

            if (pTitle > 0.01f)
            {
                DrawCenteredText(ctx, $"THAT'S A WRAP ON {stats.Year}!", bold.CreateFont(68), WithAlpha(textColor, pTitle), 286 + ((1f - pTitle) * 32f));
            }

            if (pCard > 0.01f)
            {
                var cardY = 365 + ((1f - pCard) * 45f);
                DrawGlassCard(ctx, 260, cardY, 1400, 355, 28f, pCard);

                DrawCenteredText(
                    ctx,
                    $"{stats.TotalHours:N1} hours  •  {stats.MoviesWatched} movies  •  {stats.EpisodesWatched} episodes",
                    bold.CreateFont(42),
                    WithAlpha(accent, pCard),
                    cardY + 95);

                if (stats.TopShows.Count > 0)
                {
                    DrawCenteredText(ctx, $"#1 Show: {Truncate(stats.TopShows[0].Name, 45)}", regular.CreateFont(36), WithAlpha(subColor, pCard), cardY + 190);
                }

                if (stats.TopMovies.Count > 0)
                {
                    DrawCenteredText(ctx, $"#1 Movie: {Truncate(stats.TopMovies[0].Name, 45)}", regular.CreateFont(36), WithAlpha(subColor, pCard), cardY + 260);
                }
            }

            if (pSign > 0.01f)
            {
                DrawCenteredText(ctx, $"See you in {stats.Year + 1}, {stats.Username}!", bold.CreateFont(48), WithAlpha(accent, pSign), 855 + ((1f - pSign) * 30f));
            }
        });

        return img;
    }

    private Image<Rgba32>? TryLoadUserAvatar(Guid userId)
    {
        if (userId == Guid.Empty || _userManager is null)
        {
            return null;
        }

        try
        {
            var user = _userManager.GetUserById(userId);
            var rawPath = user?.ProfileImage?.Path;
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return null;
            }

            string? resolvedPath = null;
            if (File.Exists(rawPath))
            {
                resolvedPath = rawPath;
            }
            else if (Plugin.Instance is not null)
            {
                var dataPath = Plugin.Instance.AppPaths.DataPath;
                var fileName = System.IO.Path.GetFileName(rawPath);
                string[] candidates =
                [
                    System.IO.Path.Combine(dataPath, rawPath.TrimStart('/', '\\')),
                    System.IO.Path.Combine(dataPath, "users", userId.ToString("N"), fileName),
                    System.IO.Path.Combine(dataPath, "users", userId.ToString("D"), fileName)
                ];

                resolvedPath = candidates.FirstOrDefault(File.Exists);
            }

            if (resolvedPath is null)
            {
                _logger.LogDebug("User {UserId} has ProfileImage.Path '{Path}', but file was not found.", userId, rawPath);
                return null;
            }

            return Image.Load<Rgba32>(resolvedPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load profile image for user {UserId}", userId);
            return null;
        }
    }

    private static Image<Rgba32> CreateCircularAvatar(Image<Rgba32> source, int diameter)
    {
        Image<Rgba32> square;
        lock (source)
        {
            square = source.Clone(ctx => ctx.Resize(new ResizeOptions
            {
                Size = new Size(diameter, diameter),
                Mode = ResizeMode.Crop,
                Position = AnchorPositionMode.Center
            }));
        }

        float center = (diameter - 1) / 2f;
        float radius = diameter / 2f;
        square.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < diameter; y++)
            {
                var row = accessor.GetRowSpan(y);
                float dy = y - center;
                for (int x = 0; x < diameter; x++)
                {
                    float dx = x - center;
                    float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                    if (dist >= radius)
                    {
                        row[x].A = 0;
                    }
                    else if (dist > radius - 1.5f)
                    {
                        float edgeAlpha = Math.Clamp((radius - dist) / 1.5f, 0f, 1f);
                        row[x].A = (byte)Math.Round(row[x].A * edgeAlpha);
                    }
                }
            }
        });

        return square;
    }

    private static void DrawUserAvatar(
        IImageProcessingContext ctx,
        Image<Rgba32>? avatar,
        string username,
        FontFamily bold,
        float centerX,
        float centerY,
        int diameter,
        Color accent,
        Color textColor,
        float alpha)
    {
        if (alpha <= 0.01f) return;

        float radius = diameter / 2f;
        var center = new PointF(centerX, centerY);

        // Soft ambient glow halo behind avatar
        ctx.Fill(WithAlpha(accent, 0.24f * alpha), new EllipsePolygon(center, radius + 16f));
        ctx.Fill(WithAlpha(accent, 0.14f * alpha), new EllipsePolygon(center, radius + 28f));

        if (avatar is not null)
        {
            using var circle = CreateCircularAvatar(avatar, diameter);
            int topLeftX = (int)Math.Round(centerX - radius);
            int topLeftY = (int)Math.Round(centerY - radius);
            ctx.DrawImage(circle, new Point(topLeftX, topLeftY), Math.Clamp(alpha, 0f, 1f));
        }
        else
        {
            // Sleek frosted-glass circular monogram badge when user has no Jellyfin profile photo
            ctx.Fill(Color.FromRgba(15, 23, 42, (byte)(210 * alpha)), new EllipsePolygon(center, radius));
            ctx.Fill(WithAlpha(accent, 0.22f * alpha), new EllipsePolygon(center, radius));

            var initial = string.IsNullOrWhiteSpace(username)
                ? "?"
                : username.Trim()[0].ToString().ToUpperInvariant();
            var opts = new RichTextOptions(bold.CreateFont(diameter * 0.44f))
            {
                Origin = center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ctx.DrawText(opts, initial, WithAlpha(textColor, alpha));
        }

        // Crisp glowing accent ring + subtle inner highlight border
        ctx.Draw(WithAlpha(accent, 0.92f * alpha), 4.5f, new EllipsePolygon(center, radius + 1.5f));
        ctx.Draw(Color.FromRgba(255, 255, 255, (byte)(150 * alpha)), 1.5f, new EllipsePolygon(center, radius - 1f));
    }

    private void RenderPosterImage(string outputPath, int year, string? username, UserWrappedStats? stats, WrappedThemeSettings theme)
    {
        const int w = 1000;
        const int h = 1500;
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var defaultAccent = ParseColorOrDefault(theme.AccentColor, Color.ParseHex("#C084FC"));

        using var img = CreateSlideBackground(w, h, theme, Color.ParseHex("#0F172A"), Color.ParseHex("#4C1D95"), defaultAccent, 1.0f, out var accent);

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, "JELLYFIN", bold.CreateFont(54), accent, 260, w);
            DrawCenteredText(ctx, "WRAPPED", bold.CreateFont(112), textColor, 370, w);
            DrawCenteredText(ctx, year.ToString(CultureInfo.InvariantCulture), bold.CreateFont(220), accent, 610, w);

            if (!string.IsNullOrWhiteSpace(username))
            {
                DrawCenteredText(ctx, Truncate(username.ToUpperInvariant(), 18), bold.CreateFont(52), textColor, 910, w);
            }

            if (stats is not null && stats.TotalPlays > 0)
            {
                DrawGlassCard(ctx, 110, 985, 780, 190, 26f, 1f);
                DrawCenteredText(ctx, $"{stats.TotalHours:N1} HOURS WATCHED", bold.CreateFont(40), textColor, 1055, w);
                DrawCenteredText(ctx, $"{stats.TotalPlays:N0} PLAYS", regular.CreateFont(34), subColor, 1120, w);
            }

            DrawCenteredText(ctx, "Powered by Tracearr", regular.CreateFont(28), subColor, 1380, w);
        });

        img.SaveAsPng(outputPath);
    }

    private static void DrawGlassStatCard(
        IImageProcessingContext ctx,
        FontFamily bold,
        FontFamily regular,
        float x,
        float y,
        float w,
        float h,
        string value,
        string label,
        Color accent,
        Color textColor,
        Color subColor,
        float alpha)
    {
        if (alpha <= 0.01f) return;
        DrawGlassCard(ctx, x, y, w, h, 26f, alpha);

        // Soft glowing top accent bar inside card
        var bar = BuildRoundedRectPath(x + 36f, y + 20f, w - 72f, 8f, 4f);
        ctx.Fill(WithAlpha(accent, alpha), bar);

        var valOpts = new RichTextOptions(bold.CreateFont(84))
        {
            Origin = new PointF(x + (w / 2f), y + (h * 0.47f)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(valOpts, value, WithAlpha(textColor, alpha));

        var lblOpts = new RichTextOptions(regular.CreateFont(27))
        {
            Origin = new PointF(x + (w / 2f), y + (h * 0.78f)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(lblOpts, label, WithAlpha(subColor, alpha));
    }

    private static void DrawGlassHighlightBox(
        IImageProcessingContext ctx,
        FontFamily bold,
        FontFamily regular,
        float x,
        float y,
        float w,
        float h,
        string kicker,
        string mainText,
        string subText,
        Color accent,
        Color textColor,
        Color subColor,
        float alpha)
    {
        if (alpha <= 0.01f) return;
        DrawGlassCard(ctx, x, y, w, h, 26f, alpha);

        var strip = BuildRoundedRectPath(x + 24f, y + 36f, 10f, h - 72f, 5f);
        ctx.Fill(WithAlpha(accent, alpha), strip);

        ctx.DrawText(kicker, bold.CreateFont(26), WithAlpha(accent, alpha), new PointF(x + 60, y + 46));
        ctx.DrawText(mainText, bold.CreateFont(52), WithAlpha(textColor, alpha), new PointF(x + 60, y + 115));
        if (!string.IsNullOrWhiteSpace(subText))
        {
            ctx.DrawText(subText, regular.CreateFont(29), WithAlpha(subColor, alpha), new PointF(x + 60, y + 205));
        }
    }

    private static void DrawCenteredText(IImageProcessingContext ctx, string text, Font font, Color color, float y, float width = SlideWidth)
    {
        var opts = new RichTextOptions(font)
        {
            Origin = new PointF(width / 2f, y),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(opts, text, color);
    }

    private static Image<Rgba32> CreateAnimatedGradientBackground(int width, int height, Color topLeft, Color bottomRight, double timeSec)
    {
        // Gently shift gradient angle over time so the backdrop continuously breathes
        float angleShift = MathF.Sin((float)(timeSec * 0.55)) * 0.22f;
        var p1 = new PointF(width * Math.Max(0f, angleShift), height * Math.Max(0f, -angleShift));
        var p2 = new PointF(width * (1f - Math.Max(0f, -angleShift)), height * (1f - Math.Max(0f, angleShift)));

        var img = new Image<Rgba32>(width, height);
        var brush = new LinearGradientBrush(
            p1,
            p2,
            GradientRepetitionMode.None,
            new ColorStop(0f, topLeft),
            new ColorStop(1f, bottomRight));

        img.Mutate(ctx => ctx.Fill(brush));
        return img;
    }

    private static void DrawAmbientAuras(Image<Rgba32> img, Color c1, Color c2, double timeSec)
    {
        var p1 = c1.ToPixel<Rgba32>();
        var p2 = c2.ToPixel<Rgba32>();

        // Smooth continuous orbital motion + gentle breathing radius across the entire video
        float t = (float)timeSec;
        float orb1X = (img.Width * 0.80f) + (MathF.Sin(t * 0.70f) * img.Width * 0.14f);
        float orb1Y = (img.Height * 0.22f) + (MathF.Cos(t * 0.55f) * img.Height * 0.16f);
        float orb1Scale = 1f + (MathF.Sin(t * 0.90f) * 0.08f);

        float orb2X = (img.Width * 0.18f) + (MathF.Cos(t * 0.60f) * img.Width * 0.15f);
        float orb2Y = (img.Height * 0.82f) + (MathF.Sin(t * 0.65f) * img.Height * 0.14f);
        float orb2Scale = 1f + (MathF.Cos(t * 0.85f) * 0.08f);

        // Third subtle floating mid-aura for rich Apple Music Replay depth
        float orb3X = (img.Width * 0.50f) + (MathF.Sin((t * 0.45f) + 1.5f) * img.Width * 0.24f);
        float orb3Y = (img.Height * 0.50f) + (MathF.Cos((t * 0.50f) + 0.8f) * img.Height * 0.20f);

        img.Mutate(ctx =>
        {
            ctx.Fill(Color.FromRgba(p1.R, p1.G, p1.B, 22), new EllipsePolygon(orb1X, orb1Y, img.Width * 0.34f * orb1Scale));
            ctx.Fill(Color.FromRgba(p1.R, p1.G, p1.B, 34), new EllipsePolygon(orb1X, orb1Y, img.Width * 0.20f * orb1Scale));

            ctx.Fill(Color.FromRgba(p2.R, p2.G, p2.B, 20), new EllipsePolygon(orb2X, orb2Y, img.Width * 0.30f * orb2Scale));
            ctx.Fill(Color.FromRgba(p2.R, p2.G, p2.B, 30), new EllipsePolygon(orb2X, orb2Y, img.Width * 0.18f * orb2Scale));

            ctx.Fill(Color.FromRgba(p1.R, p2.G, p1.B, 14), new EllipsePolygon(orb3X, orb3Y, img.Width * 0.24f));
        });
    }

    private async Task EncodeTimelineConcatAsync(
        string timelineConcatPath,
        double totalSeconds,
        string outputMp4Path,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            throw new InvalidOperationException("Jellyfin FFmpeg encoder path is not configured.");
        }

        var tempOutput = outputMp4Path + ".tmp.mp4";
        if (File.Exists(tempOutput))
        {
            File.Delete(tempOutput);
        }

        var args = string.Format(
            CultureInfo.InvariantCulture,
            "-y -threads 2 -f concat -safe 0 -i \"{0}\" " +
            "-f lavfi -t {1:0.###} -i anullsrc=channel_layout=stereo:sample_rate=48000 " +
            "-c:v libx264 -preset veryfast -crf 21 -pix_fmt yuv420p -r 30 " +
            "-c:a aac -b:a 128k -shortest -movflags +faststart \"{2}\"",
            timelineConcatPath,
            totalSeconds,
            tempOutput);

        var (exitCode, stderr) = await RunFfmpegAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || !File.Exists(tempOutput))
        {
            _logger.LogError("FFmpeg animated encode failed (exit {Code}): {Stderr}", exitCode, stderr);
            throw new InvalidOperationException($"FFmpeg failed with exit code {exitCode}.");
        }

        File.Move(tempOutput, outputMp4Path, overwrite: true);
    }

    private async Task EncodeSimpleConcatAsync(
        List<string> slidePaths,
        string outputMp4Path,
        int slideDurationSeconds,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            throw new InvalidOperationException("Jellyfin FFmpeg encoder path is not configured.");
        }

        var tempOutput = outputMp4Path + ".tmp.mp4";
        if (File.Exists(tempOutput))
        {
            File.Delete(tempOutput);
        }

        var concatPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(slidePaths[0])!, "concat.txt");
        var sb = new StringBuilder();
        foreach (var slide in slidePaths)
        {
            sb.AppendLine($"file '{EscapeConcatPath(slide)}'");
            sb.AppendLine($"duration {slideDurationSeconds}");
        }

        sb.AppendLine($"file '{EscapeConcatPath(slidePaths[^1])}'");
        await File.WriteAllTextAsync(concatPath, sb.ToString(), cancellationToken).ConfigureAwait(false);

        var totalSeconds = slidePaths.Count * slideDurationSeconds;
        var args =
            $"-y -f concat -safe 0 -i \"{concatPath}\" " +
            $"-f lavfi -t {totalSeconds} -i anullsrc=channel_layout=stereo:sample_rate=48000 " +
            $"-c:v libx264 -preset veryfast -tune stillimage -pix_fmt yuv420p -r 30 " +
            $"-c:a aac -b:a 128k -shortest -movflags +faststart \"{tempOutput}\"";

        var (exitCode, stderr) = await RunFfmpegAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || !File.Exists(tempOutput))
        {
            _logger.LogError("FFmpeg failed (exit {Code}): {Stderr}", exitCode, stderr);
            throw new InvalidOperationException($"FFmpeg failed with exit code {exitCode}.");
        }

        File.Move(tempOutput, outputMp4Path, overwrite: true);
    }

    private static async Task<(int ExitCode, string Stderr)> RunFfmpegAsync(
        string ffmpegPath,
        string arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start FFmpeg process.");
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (proc.ExitCode, stderr);
    }

    private static string ResolveTransitionName(string style, int index)
    {
        var s = (style ?? "auto").Trim().ToLowerInvariant();
        return s switch
        {
            "fade" => "fade",
            "smoothleft" => "smoothleft",
            "smoothup" => "smoothup",
            "dissolve" => "dissolve",
            "circleopen" => "circleopen",
            _ => AutoTransitions[index % AutoTransitions.Length]
        };
    }

    private static string EscapeConcatPath(string path) => path.Replace("\\", "/").Replace("'", "'\\''");

    private static FontFamily LoadEmbeddedFont(FontCollection fonts, string fileName) =>
        TryLoadEmbeddedFont(fonts, fileName)
        ?? throw new InvalidOperationException($"Embedded font resource '{fileName}' not found.");

    private static FontFamily? TryLoadEmbeddedFont(FontCollection fonts, string fileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

        if (resourceName is null)
        {
            return null;
        }

        using var stream = assembly.GetManifestResourceStream(resourceName);
        return stream is null ? null : fonts.Add(stream);
    }

    private static string Truncate(string input, int maxLen) =>
        input.Length <= maxLen ? input : input[..(maxLen - 1)] + "…";
}
