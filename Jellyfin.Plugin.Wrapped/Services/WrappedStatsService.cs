using System.Globalization;
using Jellyfin.Plugin.Wrapped.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Services;

/// <summary>
/// Matches Jellyfin users to Tracearr identities and computes yearly Wrapped statistics.
/// </summary>
public class WrappedStatsService
{
    private readonly TracearrClient _tracearrClient;
    private readonly ILogger<WrappedStatsService> _logger;

    public WrappedStatsService(TracearrClient tracearrClient, ILogger<WrappedStatsService> logger)
    {
        _tracearrClient = tracearrClient;
        _logger = logger;
    }

    /// <summary>
    /// Resolves a Jellyfin user to a Tracearr identity by matching external_user_id (Jellyfin GUID)
    /// first, then falling back to case-insensitive username matching.
    /// </summary>
    public static TracearrUser? MatchUser(Guid jellyfinUserId, string jellyfinUsername, IReadOnlyList<TracearrUser> tracearrUsers)
    {
        var normalizedId = NormalizeId(jellyfinUserId.ToString("N"));

        // 1. Exact match on Jellyfin external_user_id
        foreach (var user in tracearrUsers)
        {
            foreach (var account in user.Accounts)
            {
                if (!string.IsNullOrWhiteSpace(account.ExternalUserId) &&
                    string.Equals(NormalizeId(account.ExternalUserId), normalizedId, StringComparison.OrdinalIgnoreCase))
                {
                    return user;
                }
            }
        }

        // 2. Fallback: match by account username on jellyfin server_type
        foreach (var user in tracearrUsers)
        {
            if (user.Accounts.Any(a =>
                    string.Equals(a.ServerType, "jellyfin", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.Username, jellyfinUsername, StringComparison.OrdinalIgnoreCase)))
            {
                return user;
            }
        }

        // 3. Fallback: match by Tracearr identity username
        return tracearrUsers.FirstOrDefault(u =>
            string.Equals(u.Username, jellyfinUsername, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(u.IdentityName, jellyfinUsername, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Fetches Tracearr history and computes normal yearly stats for a Jellyfin user.
    /// </summary>
    public async Task<UserWrappedStats> BuildUserStatsAsync(
        Guid jellyfinUserId,
        string jellyfinUsername,
        IReadOnlyList<TracearrUser> tracearrUsers,
        int year,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        var stats = new UserWrappedStats
        {
            JellyfinUserId = jellyfinUserId,
            Username = jellyfinUsername,
            Year = year,
            GeneratedAt = DateTimeOffset.UtcNow
        };

        if (config is null || string.IsNullOrWhiteSpace(config.TracearrUrl) || string.IsNullOrWhiteSpace(config.TracearrApiKey))
        {
            _logger.LogWarning("Tracearr URL or API key is not configured.");
            return stats;
        }

        var matched = MatchUser(jellyfinUserId, jellyfinUsername, tracearrUsers);
        if (matched is null)
        {
            _logger.LogInformation("No Tracearr user matched Jellyfin user {Username} ({UserId})", jellyfinUsername, jellyfinUserId);
            return stats;
        }

        stats.TracearrUserId = matched.Id;

        var history = await _tracearrClient.GetUserHistoryForYearAsync(
            config.TracearrUrl,
            config.TracearrApiKey,
            matched.Id,
            year,
            config.TracearrServerId,
            cancellationToken).ConfigureAwait(false);

        stats.TotalPlays = history.Count;
        stats.TotalWatchTimeMs = history.Sum(h => Math.Max(0, h.DurationMs ?? 0));

        var movies = history.Where(h => string.Equals(h.MediaType, "movie", StringComparison.OrdinalIgnoreCase)).ToList();
        var episodes = history.Where(h => string.Equals(h.MediaType, "episode", StringComparison.OrdinalIgnoreCase)).ToList();

        stats.MoviesWatched = movies.Count;
        stats.EpisodesWatched = episodes.Count;
        stats.UniqueMovies = movies
            .Select(m => m.MediaTitle)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        stats.UniqueShows = episodes
            .Select(e => string.IsNullOrWhiteSpace(e.ShowTitle) ? e.MediaTitle : e.ShowTitle!)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        // Top 5 Movies (by watch time, then plays)
        stats.TopMovies = movies
            .Where(m => !string.IsNullOrWhiteSpace(m.MediaTitle))
            .GroupBy(m => m.Year.HasValue ? $"{m.MediaTitle} ({m.Year})" : m.MediaTitle, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RankedStatItem
            {
                Name = g.Key,
                Count = g.Count(),
                WatchTimeMs = g.Sum(x => Math.Max(0, x.DurationMs ?? 0))
            })
            .OrderByDescending(x => x.Count)
            .ThenByDescending(x => x.WatchTimeMs)
            .Take(5)
            .ToList();

        // Top 5 TV Shows (by episode plays, then watch time)
        stats.TopShows = episodes
            .Select(e => new { Title = string.IsNullOrWhiteSpace(e.ShowTitle) ? e.MediaTitle : e.ShowTitle!, Item = e })
            .Where(x => !string.IsNullOrWhiteSpace(x.Title))
            .GroupBy(x => x.Title, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RankedStatItem
            {
                Name = g.Key,
                Count = g.Count(),
                WatchTimeMs = g.Sum(x => Math.Max(0, x.Item.DurationMs ?? 0))
            })
            .OrderByDescending(x => x.WatchTimeMs)
            .ThenByDescending(x => x.Count)
            .Take(5)
            .ToList();

        // Top 5 Genres from history
        var genreCounts = new Dictionary<string, (int Count, long Ms)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in history)
        {
            if (item.Genres is null)
            {
                continue;
            }

            var ms = Math.Max(0, item.DurationMs ?? 0);
            foreach (var g in item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)))
            {
                genreCounts.TryGetValue(g, out var cur);
                genreCounts[g] = (cur.Count + 1, cur.Ms + ms);
            }
        }

        if (genreCounts.Count > 0)
        {
            stats.TopGenres = genreCounts
                .Select(kvp => new RankedStatItem { Name = kvp.Key, Count = kvp.Value.Count, WatchTimeMs = kvp.Value.Ms })
                .OrderByDescending(x => x.Count)
                .ThenByDescending(x => x.WatchTimeMs)
                .Take(5)
                .ToList();
        }
        else
        {
            // Fallback to Tracearr's /users/{id}/stats endpoint for top genres
            var summary = await _tracearrClient.GetUserStatsAsync(
                config.TracearrUrl,
                config.TracearrApiKey,
                matched.Id,
                cancellationToken).ConfigureAwait(false);

            if (summary?.TopGenres is not null)
            {
                stats.TopGenres = summary.TopGenres
                    .Take(5)
                    .Select(g => new RankedStatItem { Name = g.Genre, Count = g.Plays })
                    .ToList();
            }
        }

        // Favorite Device / Client (prefer Product / Player / Device — great for Moonfin!)
        var topDevice = history
            .Select(h => FirstNonEmpty(h.Product, h.Player, h.Device, h.Platform))
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .GroupBy(d => d!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Name = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .FirstOrDefault();

        if (topDevice is not null)
        {
            stats.FavoriteDevice = topDevice.Name;
            stats.FavoriteDevicePlays = topDevice.Count;
        }

        // Most Active Month
        var topMonth = history
            .Where(h => h.StartedAt.HasValue)
            .GroupBy(h => h.StartedAt!.Value.Month)
            .Select(g => new
            {
                Month = g.Key,
                Ms = g.Sum(x => Math.Max(0, x.DurationMs ?? 0)),
                Plays = g.Count()
            })
            .OrderByDescending(x => x.Ms)
            .ThenByDescending(x => x.Plays)
            .FirstOrDefault();

        if (topMonth is not null)
        {
            stats.MostActiveMonth = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(topMonth.Month);
            stats.MostActiveMonthMs = topMonth.Ms;
        }

        // Favorite Day of Week
        var topDow = history
            .Where(h => h.StartedAt.HasValue)
            .GroupBy(h => h.StartedAt!.Value.DayOfWeek)
            .Select(g => new { Day = g.Key, Ms = g.Sum(x => Math.Max(0, x.DurationMs ?? 0)), Plays = g.Count() })
            .OrderByDescending(x => x.Ms)
            .ThenByDescending(x => x.Plays)
            .FirstOrDefault();

        if (topDow is not null)
        {
            stats.FavoriteDayOfWeek = topDow.Day.ToString();
        }

        // Longest Binge Day
        var topDay = history
            .Where(h => h.StartedAt.HasValue)
            .GroupBy(h => h.StartedAt!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Select(g => new { Date = g.Key, Ms = g.Sum(x => Math.Max(0, x.DurationMs ?? 0)) })
            .OrderByDescending(x => x.Ms)
            .FirstOrDefault();

        if (topDay is not null && topDay.Ms > 0)
        {
            stats.LongestBingeDate = DateTime.TryParseExact(topDay.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                ? dt.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)
                : topDay.Date;
            stats.LongestBingeMs = topDay.Ms;
        }

        return stats;
    }

    private static string NormalizeId(string raw) => raw.Replace("-", string.Empty, StringComparison.Ordinal).Trim();

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
