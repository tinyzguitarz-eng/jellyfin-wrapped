using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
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
/// Renders personalized Wrapped stat slides, posters, and MP4 videos using ImageSharp and Jellyfin's FFmpeg.
/// </summary>
public class WrappedVideoGenerator
{
    private const int SlideWidth = 1920;
    private const int SlideHeight = 1080;

    private readonly IMediaEncoder _mediaEncoder;
    private readonly TracearrClient _tracearrClient;
    private readonly WrappedStatsService _statsService;
    private readonly ILogger<WrappedVideoGenerator> _logger;

    private readonly FontFamily _regularFamily;
    private readonly FontFamily _boldFamily;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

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
        _regularFamily = LoadEmbeddedFont(fonts, "Roboto-Regular.ttf");
        _boldFamily = LoadEmbeddedFont(fonts, "Roboto-Bold.ttf");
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
        RenderPosterImage(path, year, null, null);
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
    /// Generates (or regenerates) stats, poster, and MP4 video for a single Jellyfin user.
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
            RenderPosterImage(posterPath, year, username, stats);

            // Render slides to temp folder and stitch into MP4
            var slidesDir = System.IO.Path.Combine(outDir, "slides");
            if (Directory.Exists(slidesDir))
            {
                Directory.Delete(slidesDir, true);
            }

            Directory.CreateDirectory(slidesDir);
            var slidePaths = RenderAllSlides(stats, slidesDir);

            var slideDuration = Math.Clamp(config?.SlideDurationSeconds ?? 5, 2, 15);
            var videoPath = GetVideoPath(year, userId);
            await EncodeSlidesToMp4Async(slidePaths, videoPath, slideDuration, cancellationToken).ConfigureAwait(false);

            // Clean up intermediate slide PNGs
            try
            {
                Directory.Delete(slidesDir, true);
            }
            catch
            {
                // Ignore cleanup failure
            }

            _logger.LogInformation(
                "Generated {Year} Wrapped video for {Username} ({Plays} plays, {Hours}h) at {Path}",
                year,
                username,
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
        var slideCount = 3; // Intro + Watch Time + Outro
        if (stats.TotalPlays == 0)
        {
            slideCount = 2;
        }
        else
        {
            if (stats.TopShows.Count > 0) slideCount++;
            if (stats.TopMovies.Count > 0) slideCount++;
            if (stats.TopGenres.Count > 0) slideCount++;
            if (!string.IsNullOrWhiteSpace(stats.FavoriteDevice) || !string.IsNullOrWhiteSpace(stats.MostActiveMonth)) slideCount++;
        }

        var slideDuration = Math.Clamp(Plugin.Instance?.Configuration.SlideDurationSeconds ?? 5, 2, 15);
        return TimeSpan.FromSeconds(slideCount * slideDuration).Ticks;
    }

    private List<string> RenderAllSlides(UserWrappedStats stats, string slidesDir)
    {
        var paths = new List<string>();
        int idx = 1;

        string NextPath() => System.IO.Path.Combine(slidesDir, $"slide_{idx++:D2}.png");

        // Slide 1: Intro
        var intro = NextPath();
        RenderIntroSlide(intro, stats);
        paths.Add(intro);

        if (stats.TotalPlays == 0)
        {
            var empty = NextPath();
            RenderEmptySlide(empty, stats);
            paths.Add(empty);
            return paths;
        }

        // Slide 2: Overview / Total Watch Time
        var overview = NextPath();
        RenderOverviewSlide(overview, stats);
        paths.Add(overview);

        // Slide 3: Top TV Shows
        if (stats.TopShows.Count > 0)
        {
            var shows = NextPath();
            RenderRankedSlide(
                shows,
                $"YOUR TOP SHOWS OF {stats.Year}",
                "The series you couldn't stop watching",
                stats.TopShows,
                item => $"{item.Count} ep{(item.Count == 1 ? "" : "s")}  •  {UserWrappedStats.FormatDuration(item.WatchTimeMs)}",
                Color.ParseHex("#0F172A"),
                Color.ParseHex("#311042"),
                Color.ParseHex("#A855F7"));
            paths.Add(shows);
        }

        // Slide 4: Top Movies
        if (stats.TopMovies.Count > 0)
        {
            var movies = NextPath();
            RenderRankedSlide(
                movies,
                $"YOUR TOP MOVIES OF {stats.Year}",
                "Feature films that defined your year",
                stats.TopMovies,
                item => $"{item.Count} play{(item.Count == 1 ? "" : "s")}  •  {UserWrappedStats.FormatDuration(item.WatchTimeMs)}",
                Color.ParseHex("#0D1B2A"),
                Color.ParseHex("#1B3A4B"),
                Color.ParseHex("#06B6D4"));
            paths.Add(movies);
        }

        // Slide 5: Top Genres
        if (stats.TopGenres.Count > 0)
        {
            var genres = NextPath();
            RenderRankedSlide(
                genres,
                "YOUR TOP GENRES",
                "The moods you kept coming back to",
                stats.TopGenres,
                item => $"{item.Count} play{(item.Count == 1 ? "" : "s")}",
                Color.ParseHex("#1A1025"),
                Color.ParseHex("#4A154B"),
                Color.ParseHex("#EC4899"));
            paths.Add(genres);
        }

        // Slide 6: Viewing Habits
        if (!string.IsNullOrWhiteSpace(stats.FavoriteDevice) || !string.IsNullOrWhiteSpace(stats.MostActiveMonth))
        {
            var habits = NextPath();
            RenderHabitsSlide(habits, stats);
            paths.Add(habits);
        }

        // Slide 7: Outro
        var outro = NextPath();
        RenderOutroSlide(outro, stats);
        paths.Add(outro);

        return paths;
    }

    private void RenderIntroSlide(string outputPath, UserWrappedStats stats)
    {
        using var img = CreateGradientBackground(SlideWidth, SlideHeight, Color.ParseHex("#0B0F1A"), Color.ParseHex("#3B0764"));
        DrawAccentCircles(img, Color.ParseHex("#A855F7"), Color.ParseHex("#38BDF8"));

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, "JELLYFIN WRAPPED", _boldFamily.CreateFont(36), Color.ParseHex("#C084FC"), SlideHeight * 0.28f);
            DrawCenteredText(ctx, stats.Year.ToString(CultureInfo.InvariantCulture), _boldFamily.CreateFont(210), Color.White, SlideHeight * 0.45f);
            DrawCenteredText(ctx, $"Hey {stats.Username}, ready to relive your year?", _regularFamily.CreateFont(48), Color.ParseHex("#E2E8F0"), SlideHeight * 0.68f);
            DrawCenteredText(ctx, "Powered by Tracearr", _regularFamily.CreateFont(28), Color.ParseHex("#94A3B8"), SlideHeight * 0.88f);
        });

        img.SaveAsPng(outputPath);
    }

    private void RenderEmptySlide(string outputPath, UserWrappedStats stats)
    {
        using var img = CreateGradientBackground(SlideWidth, SlideHeight, Color.ParseHex("#0F172A"), Color.ParseHex("#1E293B"));
        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, $"No {stats.Year} watch history found yet", _boldFamily.CreateFont(64), Color.White, SlideHeight * 0.42f);
            DrawCenteredText(ctx, "Start watching on Jellyfin and check back soon!", _regularFamily.CreateFont(38), Color.ParseHex("#94A3B8"), SlideHeight * 0.55f);
        });
        img.SaveAsPng(outputPath);
    }

    private void RenderOverviewSlide(string outputPath, UserWrappedStats stats)
    {
        using var img = CreateGradientBackground(SlideWidth, SlideHeight, Color.ParseHex("#091526"), Color.ParseHex("#134E4A"));
        DrawAccentCircles(img, Color.ParseHex("#2DD4BF"), Color.ParseHex("#3B82F6"));

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, "TOTAL TIME WATCHED", _boldFamily.CreateFont(34), Color.ParseHex("#5EEAD4"), 150);
            DrawCenteredText(ctx, $"{stats.TotalHours:N1} HOURS", _boldFamily.CreateFont(148), Color.White, 310);
            DrawCenteredText(ctx, UserWrappedStats.FormatDuration(stats.TotalWatchTimeMs), _regularFamily.CreateFont(42), Color.ParseHex("#CBD5E1"), 440);

            // 3 Stat Cards
            DrawStatCard(ctx, 180, 560, 480, 320, stats.TotalPlays.ToString("N0", CultureInfo.InvariantCulture), "TOTAL PLAYS", Color.ParseHex("#2DD4BF"));
            DrawStatCard(ctx, 720, 560, 480, 320, stats.MoviesWatched.ToString("N0", CultureInfo.InvariantCulture), $"MOVIES ({stats.UniqueMovies} unique)", Color.ParseHex("#38BDF8"));
            DrawStatCard(ctx, 1260, 560, 480, 320, stats.EpisodesWatched.ToString("N0", CultureInfo.InvariantCulture), $"EPISODES ({stats.UniqueShows} shows)", Color.ParseHex("#A855F7"));
        });

        img.SaveAsPng(outputPath);
    }

    private void RenderRankedSlide(
        string outputPath,
        string title,
        string subtitle,
        List<RankedStatItem> items,
        Func<RankedStatItem, string> metricFormatter,
        Color bgStart,
        Color bgEnd,
        Color accent)
    {
        using var img = CreateGradientBackground(SlideWidth, SlideHeight, bgStart, bgEnd);
        DrawAccentCircles(img, accent, Color.ParseHex("#38BDF8"));

        var maxMetric = Math.Max(1L, items.Max(x => x.WatchTimeMs > 0 ? x.WatchTimeMs : x.Count));

        img.Mutate(ctx =>
        {
            ctx.DrawText(title, _boldFamily.CreateFont(58), Color.White, new PointF(140, 100));
            ctx.DrawText(subtitle, _regularFamily.CreateFont(32), Color.ParseHex("#CBD5E1"), new PointF(140, 175));

            float y = 280;
            for (int i = 0; i < items.Count && i < 5; i++)
            {
                var item = items[i];
                var metricVal = item.WatchTimeMs > 0 ? item.WatchTimeMs : item.Count;
                var ratio = Math.Clamp((float)metricVal / maxMetric, 0.12f, 1.0f);

                // Card background
                var cardRect = new RectangularPolygon(140, y, 1640, 125);
                ctx.Fill(Color.FromRgba(15, 23, 42, 175), cardRect);

                // Rank badge
                var rankRect = new RectangularPolygon(140, y, 100, 125);
                ctx.Fill(accent, rankRect);
                var rankText = $"#{i + 1}";
                var rankOpts = new RichTextOptions(_boldFamily.CreateFont(44))
                {
                    Origin = new PointF(190, y + 62),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                ctx.DrawText(rankOpts, rankText, Color.White);

                // Title & metric
                var displayName = Truncate(item.Name, 54);
                ctx.DrawText(displayName, _boldFamily.CreateFont(38), Color.White, new PointF(270, y + 20));
                ctx.DrawText(metricFormatter(item), _regularFamily.CreateFont(26), Color.ParseHex("#CBD5E1"), new PointF(270, y + 72));

                // Progress bar at bottom of card
                var barMaxWidth = 1480f;
                ctx.Fill(Color.FromRgba(255, 255, 255, 28), new RectangularPolygon(270, y + 109, barMaxWidth, 8));
                ctx.Fill(accent, new RectangularPolygon(270, y + 109, barMaxWidth * ratio, 8));

                y += 148;
            }
        });

        img.SaveAsPng(outputPath);
    }

    private void RenderHabitsSlide(string outputPath, UserWrappedStats stats)
    {
        using var img = CreateGradientBackground(SlideWidth, SlideHeight, Color.ParseHex("#1E1B4B"), Color.ParseHex("#312E81"));
        DrawAccentCircles(img, Color.ParseHex("#F472B6"), Color.ParseHex("#FBBF24"));

        img.Mutate(ctx =>
        {
            ctx.DrawText("HOW YOU WATCHED", _boldFamily.CreateFont(58), Color.White, new PointF(140, 100));
            ctx.DrawText($"Your {stats.Year} streaming habits", _regularFamily.CreateFont(32), Color.ParseHex("#CBD5E1"), new PointF(140, 175));

            DrawHighlightBox(
                ctx, 140, 290, 780, 300,
                "FAVORITE CLIENT",
                Truncate(stats.FavoriteDevice ?? "Jellyfin", 24),
                stats.FavoriteDevicePlays > 0 ? $"{stats.FavoriteDevicePlays:N0} plays" : string.Empty,
                Color.ParseHex("#38BDF8"));

            DrawHighlightBox(
                ctx, 990, 290, 780, 300,
                "BUSIEST MONTH",
                stats.MostActiveMonth ?? "—",
                stats.MostActiveMonthMs > 0 ? UserWrappedStats.FormatDuration(stats.MostActiveMonthMs) : string.Empty,
                Color.ParseHex("#A855F7"));

            DrawHighlightBox(
                ctx, 140, 640, 780, 300,
                "FAVORITE DAY",
                stats.FavoriteDayOfWeek ?? "—",
                "Your prime watch day",
                Color.ParseHex("#F472B6"));

            DrawHighlightBox(
                ctx, 990, 640, 780, 300,
                "BIGGEST BINGE DAY",
                stats.LongestBingeDate ?? "—",
                stats.LongestBingeMs > 0 ? UserWrappedStats.FormatDuration(stats.LongestBingeMs) : string.Empty,
                Color.ParseHex("#FBBF24"));
        });

        img.SaveAsPng(outputPath);
    }

    private void RenderOutroSlide(string outputPath, UserWrappedStats stats)
    {
        using var img = CreateGradientBackground(SlideWidth, SlideHeight, Color.ParseHex("#0B0F1A"), Color.ParseHex("#1E1B4B"));
        DrawAccentCircles(img, Color.ParseHex("#2DD4BF"), Color.ParseHex("#A855F7"));

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, $"THAT'S A WRAP ON {stats.Year}!", _boldFamily.CreateFont(78), Color.White, 280);
            DrawCenteredText(
                ctx,
                $"{stats.TotalHours:N1} hours  •  {stats.MoviesWatched} movies  •  {stats.EpisodesWatched} episodes",
                _regularFamily.CreateFont(44),
                Color.ParseHex("#C084FC"),
                430);

            if (stats.TopShows.Count > 0)
            {
                DrawCenteredText(ctx, $"#1 Show: {Truncate(stats.TopShows[0].Name, 45)}", _boldFamily.CreateFont(38), Color.ParseHex("#E2E8F0"), 560);
            }

            if (stats.TopMovies.Count > 0)
            {
                DrawCenteredText(ctx, $"#1 Movie: {Truncate(stats.TopMovies[0].Name, 45)}", _boldFamily.CreateFont(38), Color.ParseHex("#E2E8F0"), 630);
            }

            DrawCenteredText(ctx, $"See you in {stats.Year + 1}, {stats.Username}!", _boldFamily.CreateFont(50), Color.ParseHex("#5EEAD4"), 810);
        });

        img.SaveAsPng(outputPath);
    }

    private void RenderPosterImage(string outputPath, int year, string? username, UserWrappedStats? stats)
    {
        const int w = 1000;
        const int h = 1500;
        using var img = CreateGradientBackground(w, h, Color.ParseHex("#0F172A"), Color.ParseHex("#4C1D95"));
        DrawAccentCircles(img, Color.ParseHex("#A855F7"), Color.ParseHex("#06B6D4"));

        img.Mutate(ctx =>
        {
            DrawCenteredText(ctx, "JELLYFIN", _boldFamily.CreateFont(54), Color.ParseHex("#C084FC"), 260, w);
            DrawCenteredText(ctx, "WRAPPED", _boldFamily.CreateFont(112), Color.White, 370, w);
            DrawCenteredText(ctx, year.ToString(CultureInfo.InvariantCulture), _boldFamily.CreateFont(220), Color.ParseHex("#5EEAD4"), 610, w);

            if (!string.IsNullOrWhiteSpace(username))
            {
                DrawCenteredText(ctx, Truncate(username.ToUpperInvariant(), 18), _boldFamily.CreateFont(52), Color.White, 910, w);
            }

            if (stats is not null && stats.TotalPlays > 0)
            {
                DrawCenteredText(ctx, $"{stats.TotalHours:N1} HOURS WATCHED", _boldFamily.CreateFont(40), Color.ParseHex("#E2E8F0"), 1040, w);
                DrawCenteredText(ctx, $"{stats.TotalPlays:N0} PLAYS", _regularFamily.CreateFont(34), Color.ParseHex("#CBD5E1"), 1110, w);
            }

            DrawCenteredText(ctx, "Powered by Tracearr", _regularFamily.CreateFont(28), Color.ParseHex("#94A3B8"), 1380, w);
        });

        img.SaveAsPng(outputPath);
    }

    private void DrawStatCard(IImageProcessingContext ctx, float x, float y, float w, float h, string value, string label, Color accent)
    {
        ctx.Fill(Color.FromRgba(15, 23, 42, 185), new RectangularPolygon(x, y, w, h));
        ctx.Fill(accent, new RectangularPolygon(x, y, w, 10));

        var valOpts = new RichTextOptions(_boldFamily.CreateFont(84))
        {
            Origin = new PointF(x + (w / 2f), y + (h * 0.44f)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(valOpts, value, Color.White);

        var lblOpts = new RichTextOptions(_regularFamily.CreateFont(28))
        {
            Origin = new PointF(x + (w / 2f), y + (h * 0.76f)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ctx.DrawText(lblOpts, label, Color.ParseHex("#CBD5E1"));
    }

    private void DrawHighlightBox(IImageProcessingContext ctx, float x, float y, float w, float h, string kicker, string mainText, string subText, Color accent)
    {
        ctx.Fill(Color.FromRgba(15, 23, 42, 185), new RectangularPolygon(x, y, w, h));
        ctx.Fill(accent, new RectangularPolygon(x, y, 12, h));

        ctx.DrawText(kicker, _boldFamily.CreateFont(28), accent, new PointF(x + 48, y + 42));
        ctx.DrawText(mainText, _boldFamily.CreateFont(54), Color.White, new PointF(x + 48, y + 115));
        if (!string.IsNullOrWhiteSpace(subText))
        {
            ctx.DrawText(subText, _regularFamily.CreateFont(30), Color.ParseHex("#CBD5E1"), new PointF(x + 48, y + 205));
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

        // Build FFmpeg concat demuxer file for reliable cross-platform encoding
        var concatPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(slidePaths[0])!, "concat.txt");
        var sb = new StringBuilder();
        foreach (var slide in slidePaths)
        {
            var escaped = slide.Replace("\\", "/").Replace("'", "'\\''");
            sb.AppendLine($"file '{escaped}'");
            sb.AppendLine($"duration {slideDurationSeconds}");
        }

        // Repeat last frame per FFmpeg concat demuxer spec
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

    private static FontFamily LoadEmbeddedFont(FontCollection fonts, string fileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Embedded font resource '{fileName}' not found.");

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Failed to open font resource '{resourceName}'.");

        return fonts.Add(stream);
    }

    private static string Truncate(string input, int maxLen) =>
        input.Length <= maxLen ? input : input[..(maxLen - 1)] + "…";
}
