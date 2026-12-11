using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Wrapped.Models;

/// <summary>
/// Generic cursor-paginated response envelope from Tracearr Public API v2.
/// </summary>
public class TracearrCursorPage<T>
{
    [JsonPropertyName("data")]
    public List<T> Data { get; set; } = [];

    [JsonPropertyName("meta")]
    public TracearrCursorMeta? Meta { get; set; }
}

public class TracearrCursorMeta
{
    [JsonPropertyName("nextCursor")]
    public string? NextCursor { get; set; }

    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }
}

/// <summary>
/// A Tracearr identity returned by GET /api/v2/public/users.
/// </summary>
public class TracearrUser
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("identity_name")]
    public string? IdentityName { get; set; }

    [JsonPropertyName("accounts")]
    public List<TracearrAccount> Accounts { get; set; } = [];
}

public class TracearrAccount
{
    [JsonPropertyName("server_id")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("server_type")]
    public string ServerType { get; set; } = string.Empty;

    [JsonPropertyName("server_user_id")]
    public string ServerUserId { get; set; } = string.Empty;

    [JsonPropertyName("external_user_id")]
    public string ExternalUserId { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("removed_at")]
    public string? RemovedAt { get; set; }
}

/// <summary>
/// Summary stats returned by GET /api/v2/public/users/{id}/stats.
/// </summary>
public class TracearrUserStatsResponse
{
    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = string.Empty;

    [JsonPropertyName("windows")]
    public Dictionary<string, TracearrStatsWindow> Windows { get; set; } = new();

    [JsonPropertyName("top_genres")]
    public List<TracearrGenreStat> TopGenres { get; set; } = [];
}

public class TracearrStatsWindow
{
    [JsonPropertyName("plays")]
    public int Plays { get; set; }

    [JsonPropertyName("watch_time_ms")]
    public long WatchTimeMs { get; set; }
}

public class TracearrGenreStat
{
    [JsonPropertyName("genre")]
    public string Genre { get; set; } = string.Empty;

    [JsonPropertyName("plays")]
    public int Plays { get; set; }
}

/// <summary>
/// A single watch-history play chain returned by GET /api/v2/public/history.
/// </summary>
public class TracearrHistoryItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("server_id")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("server_type")]
    public string ServerType { get; set; } = string.Empty;

    [JsonPropertyName("media_type")]
    public string MediaType { get; set; } = string.Empty;

    [JsonPropertyName("media_title")]
    public string MediaTitle { get; set; } = string.Empty;

    [JsonPropertyName("show_title")]
    public string? ShowTitle { get; set; }

    [JsonPropertyName("season_number")]
    public int? SeasonNumber { get; set; }

    [JsonPropertyName("episode_number")]
    public int? EpisodeNumber { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("artist_name")]
    public string? ArtistName { get; set; }

    [JsonPropertyName("duration_ms")]
    public long? DurationMs { get; set; }

    [JsonPropertyName("total_duration_ms")]
    public long? TotalDurationMs { get; set; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; set; }

    [JsonPropertyName("watched")]
    public bool Watched { get; set; }

    [JsonPropertyName("device")]
    public string? Device { get; set; }

    [JsonPropertyName("player")]
    public string? Player { get; set; }

    [JsonPropertyName("product")]
    public string? Product { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("genres")]
    public List<string>? Genres { get; set; }
}
