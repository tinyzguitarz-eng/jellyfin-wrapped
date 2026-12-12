using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Models;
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
/// Renders personalized Wrapped stat slides, live PNG previews, posters, and MP4 videos
/// using ImageSharp + embedded fonts + Jellyfin's built-in FFmpeg.
/// </summary>
public class WrappedVideoGenerator
{
    private const int SlideWidth = 1920;
    private const int SlideHeight = 1080;

    private readonly IMediaEncoder _mediaEncoder;
    private readonly TracearrClient _tracearrClient;
    private readonly WrappedStatsService _statsService;
    private readonly ILogger<WrappedVideoGenerator> _logger;

    private readonly Dictionary<string, (FontFamily Regular, FontFamily Bold)> _fontPairs;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new();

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
        ILogger<WrappedVideoGenerator> logger)
    {
        _mediaEncoder = mediaEncoder;
        _tracearrClient = tracearrClient;
        _statsService = statsService;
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
            TotalWatchTimeMs = 1_125_000_000, // 312.5 hours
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
            LongestBingeMs = 28_800_000
        };
    }

    /// <summary>
    /// Renders a single slide in memory as a PNG byte array for live preview in the Dashboard Slide Studio.
    /// </summary>
    public byte[] RenderSlidePreviewPng(
        UserWrappedStats stats,
        string slideKey,
        WrappedThemeSettings? themeOverride = null,
        int previewWidth = 960)
    {
        var theme = themeOverride ?? Plugin.Instance?.Configuration.Theme ?? new WrappedThemeSettings();
        using var img = RenderSingleSlideImage(stats, slideKey, theme);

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
    /// Generates (or regenerates) stats, poster, and MP4 video for a single Jellyfin user
    /// using their configured enabled cards and the active theme customization.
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

            // Render enabled slides to temp folder and stitch into MP4
            var slidesDir = System.IO.Path.Combine(outDir, "slides");
            if (Directory.Exists(slidesDir))
            {
                Directory.Delete(slidesDir, true);
            }

            Directory.CreateDirectory(slidesDir);
            var slidePaths = RenderSelectedSlides(stats, slidesDir, enabledCards, theme);

            var slideDuration = Math.Clamp(config?.SlideDurationSeconds ?? 5, 2, 15);
            var videoPath = GetVideoPath(year, userId);
            await EncodeSlidesToMp4Async(slidePaths, videoPath, slideDuration, cancellationToken).ConfigureAwait(false);

            try
            {
                Directory.Delete(slidesDir, true);
            }
            catch
            {
                // Ignore cleanup failure
            }

            _logger.LogInformation(
                "Generated {Year} Wrapped video for {Username} ({Slides} slides, {Plays} plays, {Hours}h) at {Path}",
                year,
                username,
                slidePaths.Count,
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
        var slideCount = GetEffectiveSlideKeys(stats, enabledCards).Count;
        var slideDuration = Math.Clamp(config?.SlideDurationSeconds ?? 5, 2, 15);
        return TimeSpan.FromSeconds(Math.Max(1, slideCount) * slideDuration).Ticks;
    }

    /// <summary>
    /// Determines which slides will actually be rendered for a user given their stats and enabled card list.
    /// </summary>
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
                    if (!string.IsNullOrWhiteSpace(stats.FavoriteDevice) || !string.IsNullOrWhiteSpace(stats.MostActiveMonth))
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

    private List<string> RenderSelectedSlides(
        UserWrappedStats stats,
        string slidesDir,
        IReadOnlyList<string> enabledCards,
        WrappedThemeSettings theme)
    {
        var keys = GetEffectiveSlideKeys(stats, enabledCards);
        var paths = new List<string>(keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            var path = System.IO.Path.Combine(slidesDir, $"slide_{i + 1:D2}_{keys[i]}.png");
            using var img = RenderSingleSlideImage(stats, keys[i], theme);
            img.SaveAsPng(path);
            paths.Add(path);
        }

        return paths;
    }

    private Image<Rgba32> RenderSingleSlideImage(UserWrappedStats stats, string slideKey, WrappedThemeSettings theme)
    {
        return slideKey.ToLowerInvariant() switch
        {
            WrappedCardKeys.Intro => RenderIntroSlide(stats, theme),
            WrappedCardKeys.Overview => RenderOverviewSlide(stats, theme),
            WrappedCardKeys.TopShows => RenderRankedSlide(
                $"YOUR TOP SHOWS OF {stats.Year}",
                "The series you couldn't stop watching",
                stats.TopShows,
                item => $"{item.Count} ep{(item.Count == 1 ? "" : "s")}  •  {UserWrappedStats.FormatDuration(item.WatchTimeMs)}",
                Color.ParseHex("#0F172A"),
                Color.ParseHex("#311042"),
                Color.ParseHex("#A855F7"),
                theme),
            WrappedCardKeys.TopMovies => RenderRankedSlide(
                $"YOUR TOP MOVIES OF {stats.Year}",
                "Feature films that defined your year",
                stats.TopMovies,
                item => $"{item.Count} play{(item.Count == 1 ? "" : "s")}  •  {UserWrappedStats.FormatDuration(item.WatchTimeMs)}",
                Color.ParseHex("#0D1B2A"),
                Color.ParseHex("#1B3A4B"),
                Color.ParseHex("#06B6D4"),
                theme),
            WrappedCardKeys.TopGenres => RenderRankedSlide(
                "YOUR TOP GENRES",
                "The moods you kept coming back to",
                stats.TopGenres,
                item => $"{item.Count} play{(item.Count == 1 ? "" : "s")}",
                Color.ParseHex("#1A1025"),
                Color.ParseHex("#4A154B"),
                Color.ParseHex("#EC4899"),
                theme),
            WrappedCardKeys.Habits => RenderHabitsSlide(stats, theme),
            WrappedCardKeys.Outro => RenderOutroSlide(stats, theme),
            _ => RenderEmptySlide(stats, theme)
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

    private static Image<Rgba32> CreateSlideBackground(
        int width,
        int height,
        WrappedThemeSettings theme,
        Color defaultStart,
        Color defaultEnd,
        Color defaultAccent,
        out Color resolvedAccent)
    {
        var style = (theme.BackgroundStyle ?? "per_slide").Trim().ToLowerInvariant();
        var userAccent = ParseColorOrDefault(theme.AccentColor, defaultAccent);

        Image<Rgba32> img;
        if (style == "solid")
        {
            var bg = ParseColorOrDefault(theme.BackgroundColorStart, defaultStart);
            img = new Image<Rgba32>(width, height, bg.ToPixel<Rgba32>());
            resolvedAccent = userAccent;
        }
        else if (style == "gradient")
        {
            var c1 = ParseColorOrDefault(theme.BackgroundColorStart, defaultStart);
            var c2 = ParseColorOrDefault(theme.BackgroundColorEnd, defaultEnd);
            img = CreateGradientBackground(width, height, c1, c2);
            resolvedAccent = userAccent;
        }
        else
        {
            img = CreateGradientBackground(width, height, defaultStart, defaultEnd);
            resolvedAccent = defaultAccent;
        }

        if (theme.ShowAccentGlow)
        {
            DrawAccentCircles(img, resolvedAccent, Color.ParseHex("#38BDF8"));
        }

        return img;
    }

    private Image<Rgba32> RenderIntroSlide(UserWrappedStats stats, WrappedThemeSettings theme)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#E2E8F0"));
        var defaultAccent = ParseColorOrDefault(theme.AccentColor, Color.ParseHex("#C084FC"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#0B0F1A"), Color.ParseHex("#3B0764"), defaultAccent, out var accent);

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, "JELLYFIN WRAPPED", bold.CreateFont(36), accent, SlideHeight * 0.28f);
            DrawCenteredText(ctx, stats.Year.ToString(CultureInfo.InvariantCulture), bold.CreateFont(210), textColor, SlideHeight * 0.45f);
            DrawCenteredText(ctx, $"Hey {stats.Username}, ready to relive your year?", regular.CreateFont(48), subColor, SlideHeight * 0.68f);
            DrawCenteredText(ctx, "Powered by Tracearr", regular.CreateFont(28), subColor, SlideHeight * 0.88f);
        });

        return img;
    }

    private Image<Rgba32> RenderEmptySlide(UserWrappedStats stats, WrappedThemeSettings theme)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#94A3B8"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#0F172A"), Color.ParseHex("#1E293B"), Color.ParseHex("#A855F7"), out _);

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, $"No {stats.Year} watch history found yet", bold.CreateFont(64), textColor, SlideHeight * 0.42f);
            DrawCenteredText(ctx, "Start watching on Jellyfin and check back soon!", regular.CreateFont(38), subColor, SlideHeight * 0.55f);
        });
        return img;
    }

    private Image<Rgba32> RenderOverviewSlide(UserWrappedStats stats, WrappedThemeSettings theme)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#091526"), Color.ParseHex("#134E4A"), Color.ParseHex("#2DD4BF"), out var accent);

        var isPerSlide = string.Equals(theme.BackgroundStyle, "per_slide", StringComparison.OrdinalIgnoreCase);
        var card1Accent = isPerSlide ? Color.ParseHex("#2DD4BF") : accent;
        var card2Accent = isPerSlide ? Color.ParseHex("#38BDF8") : accent;
        var card3Accent = isPerSlide ? Color.ParseHex("#A855F7") : accent;

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, "TOTAL TIME WATCHED", bold.CreateFont(34), accent, 150);
            DrawCenteredText(ctx, $"{stats.TotalHours:N1} HOURS", bold.CreateFont(148), textColor, 310);
            DrawCenteredText(ctx, UserWrappedStats.FormatDuration(stats.TotalWatchTimeMs), regular.CreateFont(42), subColor, 440);

            DrawStatCard(ctx, bold, regular, 180, 560, 480, 320, stats.TotalPlays.ToString("N0", CultureInfo.InvariantCulture), "TOTAL PLAYS", card1Accent, textColor, subColor);
            DrawStatCard(ctx, bold, regular, 720, 560, 480, 320, stats.MoviesWatched.ToString("N0", CultureInfo.InvariantCulture), $"MOVIES ({stats.UniqueMovies} unique)", card2Accent, textColor, subColor);
            DrawStatCard(ctx, bold, regular, 1260, 560, 480, 320, stats.EpisodesWatched.ToString("N0", CultureInfo.InvariantCulture), $"EPISODES ({stats.UniqueShows} shows)", card3Accent, textColor, subColor);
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
        WrappedThemeSettings theme)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, bgStart, bgEnd, defaultAccent, out var accent);

        var maxMetric = items.Count > 0 ? Math.Max(1L, items.Max(x => x.WatchTimeMs > 0 ? x.WatchTimeMs : x.Count)) : 1L;

        img.Mutate(ctx =>
        {
            ctx.DrawText(title, bold.CreateFont(58), textColor, new PointF(140, 100));
            ctx.DrawText(subtitle, regular.CreateFont(32), subColor, new PointF(140, 175));

            if (items.Count == 0)
            {
                DrawCenteredText(ctx, "No items recorded for this category yet.", regular.CreateFont(42), subColor, SlideHeight * 0.52f);
                return;
            }

            float y = 280;
            for (int i = 0; i < items.Count && i < 5; i++)
            {
                var item = items[i];
                var metricVal = item.WatchTimeMs > 0 ? item.WatchTimeMs : item.Count;
                var ratio = Math.Clamp((float)metricVal / maxMetric, 0.12f, 1.0f);

                ctx.Fill(Color.FromRgba(15, 23, 42, 175), new RectangularPolygon(140, y, 1640, 125));
                ctx.Fill(accent, new RectangularPolygon(140, y, 100, 125));

                var rankOpts = new RichTextOptions(bold.CreateFont(44))
                {
                    Origin = new PointF(190, y + 62),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                ctx.DrawText(rankOpts, $"#{i + 1}", Color.White);

                ctx.DrawText(Truncate(item.Name, 54), bold.CreateFont(38), textColor, new PointF(270, y + 20));
                ctx.DrawText(metricFormatter(item), regular.CreateFont(26), subColor, new PointF(270, y + 72));

                const float barMaxWidth = 1480f;
                ctx.Fill(Color.FromRgba(255, 255, 255, 28), new RectangularPolygon(270, y + 109, barMaxWidth, 8));
                ctx.Fill(accent, new RectangularPolygon(270, y + 109, barMaxWidth * ratio, 8));

                y += 148;
            }
        });

        return img;
    }

    private Image<Rgba32> RenderHabitsSlide(UserWrappedStats stats, WrappedThemeSettings theme)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#1E1B4B"), Color.ParseHex("#312E81"), Color.ParseHex("#F472B6"), out var accent);

        var isPerSlide = string.Equals(theme.BackgroundStyle, "per_slide", StringComparison.OrdinalIgnoreCase);

        img.Mutate(ctx =>
        {
            ctx.DrawText("HOW YOU WATCHED", bold.CreateFont(58), textColor, new PointF(140, 100));
            ctx.DrawText($"Your {stats.Year} streaming habits", regular.CreateFont(32), subColor, new PointF(140, 175));

            DrawHighlightBox(
                ctx, bold, regular, 140, 290, 780, 300,
                "FAVORITE CLIENT",
                Truncate(stats.FavoriteDevice ?? "Jellyfin", 24),
                stats.FavoriteDevicePlays > 0 ? $"{stats.FavoriteDevicePlays:N0} plays" : string.Empty,
                isPerSlide ? Color.ParseHex("#38BDF8") : accent, textColor, subColor);

            DrawHighlightBox(
                ctx, bold, regular, 990, 290, 780, 300,
                "BUSIEST MONTH",
                stats.MostActiveMonth ?? "—",
                stats.MostActiveMonthMs > 0 ? UserWrappedStats.FormatDuration(stats.MostActiveMonthMs) : string.Empty,
                isPerSlide ? Color.ParseHex("#A855F7") : accent, textColor, subColor);

            DrawHighlightBox(
                ctx, bold, regular, 140, 640, 780, 300,
                "FAVORITE DAY",
                stats.FavoriteDayOfWeek ?? "—",
                "Your prime watch day",
                isPerSlide ? Color.ParseHex("#F472B6") : accent, textColor, subColor);

            DrawHighlightBox(
                ctx, bold, regular, 990, 640, 780, 300,
                "BIGGEST BINGE DAY",
                stats.LongestBingeDate ?? "—",
                stats.LongestBingeMs > 0 ? UserWrappedStats.FormatDuration(stats.LongestBingeMs) : string.Empty,
                isPerSlide ? Color.ParseHex("#FBBF24") : accent, textColor, subColor);
        });

        return img;
    }

    private Image<Rgba32> RenderOutroSlide(UserWrappedStats stats, WrappedThemeSettings theme)
    {
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#E2E8F0"));
        var defaultAccent = ParseColorOrDefault(theme.AccentColor, Color.ParseHex("#C084FC"));
        var img = CreateSlideBackground(SlideWidth, SlideHeight, theme, Color.ParseHex("#0B0F1A"), Color.ParseHex("#1E1B4B"), defaultAccent, out var accent);

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, $"THAT'S A WRAP ON {stats.Year}!", bold.CreateFont(78), textColor, 280);
            DrawCenteredText(
                ctx,
                $"{stats.TotalHours:N1} hours  •  {stats.MoviesWatched} movies  •  {stats.EpisodesWatched} episodes",
                regular.CreateFont(44),
                accent,
                430);

            if (stats.TopShows.Count > 0)
            {
                DrawCenteredText(ctx, $"#1 Show: {Truncate(stats.TopShows[0].Name, 45)}", bold.CreateFont(38), subColor, 560);
            }

            if (stats.TopMovies.Count > 0)
            {
                DrawCenteredText(ctx, $"#1 Movie: {Truncate(stats.TopMovies[0].Name, 45)}", bold.CreateFont(38), subColor, 630);
            }

            DrawCenteredText(ctx, $"See you in {stats.Year + 1}, {stats.Username}!", bold.CreateFont(50), accent, 810);
        });

        return img;
    }

    private void RenderPosterImage(string outputPath, int year, string? username, UserWrappedStats? stats, WrappedThemeSettings theme)
    {
        const int w = 1000;
        const int h = 1500;
        var (regular, bold) = ResolveFonts(theme);
        var textColor = ParseColorOrDefault(theme.TextColor, Color.White);
        var subColor = ParseColorOrDefault(theme.SecondaryTextColor, Color.ParseHex("#CBD5E1"));
        var defaultAccent = ParseColorOrDefault(theme.AccentColor, Color.ParseHex("#C084FC"));

        using var img = CreateSlideBackground(w, h, theme, Color.ParseHex("#0F172A"), Color.ParseHex("#4C1D95"), defaultAccent, out var accent);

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
                DrawCenteredText(ctx, $"{stats.TotalHours:N1} HOURS WATCHED", bold.CreateFont(40), textColor, 1040, w);
                DrawCenteredText(ctx, $"{stats.TotalPlays:N0} PLAYS", regular.CreateFont(34), subColor, 1110, w);
            }

            DrawCenteredText(ctx, "Powered by Tracearr", regular.CreateFont(28), subColor, 1380, w);
        });

        img.SaveAsPng(outputPath);
    }

    private static void DrawStatCard(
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
        Color subColor)
    {
        ctx.Fill(Color.FromRgba(15, 23, 42, 185), new RectangularPolygon(x, y, w, h));
        ctx.Fill(accent, new RectangularPolygon(x, y, w, 10));

        var valOpts = new RichTextOptions(bold.CreateFont(84))
        {
            Origin = new PointF(x + (w / 2f), y + (h * 0.44f)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(valOpts, value, textColor);

        var lblOpts = new RichTextOptions(regular.CreateFont(28))
        {
            Origin = new PointF(x + (w / 2f), y + (h * 0.76f)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(lblOpts, label, subColor);
    }

    private static void DrawHighlightBox(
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
        Color subColor)
    {
        ctx.Fill(Color.FromRgba(15, 23, 42, 185), new RectangularPolygon(x, y, w, h));
        ctx.Fill(accent, new RectangularPolygon(x, y, 12, h));

        ctx.DrawText(kicker, bold.CreateFont(28), accent, new PointF(x + 48, y + 42));
        ctx.DrawText(mainText, bold.CreateFont(54), textColor, new PointF(x + 48, y + 115));
        if (!string.IsNullOrWhiteSpace(subText))
        {
            ctx.DrawText(subText, regular.CreateFont(30), subColor, new PointF(x + 48, y + 205));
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

    private static Image<Rgba32> CreateGradientBackground(int width, int height, Color topLeft, Color bottomRight)
    {
        var img = new Image<Rgba32>(width, height);
        var brush = new LinearGradientBrush(
            new PointF(0, 0),
            new PointF(width, height),
            GradientRepetitionMode.None,
            new ColorStop(0f, topLeft),
            new ColorStop(1f, bottomRight));

        img.Mutate(ctx => ctx.Fill(brush));
        return img;
    }

    private static void DrawAccentCircles(Image<Rgba32> img, Color c1, Color c2)
    {
        var p1 = c1.ToPixel<Rgba32>();
        var p2 = c2.ToPixel<Rgba32>();
        var soft1 = Color.FromRgba(p1.R, p1.G, p1.B, 34);
        var soft2 = Color.FromRgba(p2.R, p2.G, p2.B, 28);

        img.Mutate(ctx =>
        {
            ctx.Fill(soft1, new EllipsePolygon(img.Width * 0.88f, img.Height * 0.14f, img.Width * 0.28f));
            ctx.Fill(soft2, new EllipsePolygon(img.Width * 0.10f, img.Height * 0.90f, img.Width * 0.25f));
        });
    }

    private async Task EncodeSlidesToMp4Async(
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
            var escaped = slide.Replace("\\", "/").Replace("'", "'\\''");
            sb.AppendLine($"file '{escaped}'");
            sb.AppendLine($"duration {slideDurationSeconds}");
        }

        var lastEscaped = slidePaths[^1].Replace("\\", "/").Replace("'", "'\\''");
        sb.AppendLine($"file '{lastEscaped}'");
        await File.WriteAllTextAsync(concatPath, sb.ToString(), cancellationToken).ConfigureAwait(false);

        var totalSeconds = slidePaths.Count * slideDurationSeconds;
        var args =
            $"-y -f concat -safe 0 -i \"{concatPath}\" " +
            $"-f lavfi -t {totalSeconds} -i anullsrc=channel_layout=stereo:sample_rate=48000 " +
            $"-c:v libx264 -preset veryfast -tune stillimage -pix_fmt yuv420p -r 30 " +
            $"-c:a aac -b:a 128k -shortest -movflags +faststart \"{tempOutput}\"";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start FFmpeg process.");
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0 || !File.Exists(tempOutput))
        {
            _logger.LogError("FFmpeg failed (exit {Code}): {Stderr}", proc.ExitCode, stderr);
            throw new InvalidOperationException($"FFmpeg failed with exit code {proc.ExitCode}.");
        }

        File.Move(tempOutput, outputMp4Path, overwrite: true);
    }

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
