namespace Jellyfin.Plugin.Wrapped.Models;

/// <summary>
/// Aggregated yearly Wrapped statistics for a single Jellyfin user.
/// </summary>
public class UserWrappedStats
{
    public Guid JellyfinUserId { get; set; }

    public string Username { get; set; } = string.Empty;

    public string? TracearrUserId { get; set; }

    public int Year { get; set; }

    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.UtcNow;

    public long TotalWatchTimeMs { get; set; }

    public int TotalPlays { get; set; }

    public int MoviesWatched { get; set; }

    public int EpisodesWatched { get; set; }

    public int UniqueMovies { get; set; }

    public int UniqueShows { get; set; }

    public List<RankedStatItem> TopMovies { get; set; } = [];

    public List<RankedStatItem> TopShows { get; set; } = [];

    public List<RankedStatItem> TopGenres { get; set; } = [];

    public string? FavoriteDevice { get; set; }

    public int FavoriteDevicePlays { get; set; }

    public string? MostActiveMonth { get; set; }

    public long MostActiveMonthMs { get; set; }

    public string? FavoriteDayOfWeek { get; set; }

    public string? LongestBingeDate { get; set; }

    public long LongestBingeMs { get; set; }

    /// <summary>
    /// 1-based rank of this user's watch time among all users on the server for the year (0 if unranked).
    /// </summary>
    public int ServerWatchTimeRank { get; set; }

    /// <summary>
    /// Total number of users on the server included in the watch time ranking.
    /// </summary>
    public int TotalRankedUsers { get; set; }

    /// <summary>
    /// Number of plays per calendar month (index 0 = January .. index 11 = December).
    /// </summary>
    public int[] MonthlyPlays { get; set; } = new int[12];

    public double TotalHours => Math.Round(TotalWatchTimeMs / 3_600_000.0, 1);

    public string FormatOverview()
    {
        if (TotalPlays == 0)
        {
            return $"Your {Year} Jellyfin Wrapped — no watch history recorded in Tracearr for {Year} yet.";
        }

        var parts = new List<string>
        {
            $"Your {Year} Jellyfin Wrapped for {Username}!",
            $"Total watch time: {FormatDuration(TotalWatchTimeMs)} across {TotalPlays} plays ({MoviesWatched} movies, {EpisodesWatched} episodes)."
        };

        if (TopShows.Count > 0)
        {
            parts.Add($"Top Show: {TopShows[0].Name} ({TopShows[0].Count} episodes).");
        }

        if (TopMovies.Count > 0)
        {
            parts.Add($"Top Movie: {TopMovies[0].Name}.");
        }

        if (TopGenres.Count > 0)
        {
            parts.Add($"Top Genre: {TopGenres[0].Name}.");
        }

        if (!string.IsNullOrWhiteSpace(FavoriteDevice))
        {
            parts.Add($"Favorite Device: {FavoriteDevice}.");
        }

        if (!string.IsNullOrWhiteSpace(MostActiveMonth))
        {
            parts.Add($"Busiest Month: {MostActiveMonth}.");
        }

        return string.Join(" ", parts);
    }

    public static string FormatDuration(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        var totalHours = (int)ts.TotalHours;
        if (totalHours >= 24)
        {
            var days = totalHours / 24;
            var remHours = totalHours % 24;
            return $"{days}d {remHours}h ({totalHours:N0} hrs)";
        }

        if (totalHours > 0)
        {
            return $"{totalHours}h {ts.Minutes}m";
        }

        return $"{Math.Max(1, ts.Minutes)}m";
    }
}

public class RankedStatItem
{
    public string Name { get; set; } = string.Empty;

    public int Count { get; set; }

    public long WatchTimeMs { get; set; }
}
