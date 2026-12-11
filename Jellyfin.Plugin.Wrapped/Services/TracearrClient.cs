using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Plugin.Wrapped.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Services;

/// <summary>
/// HTTP client for Tracearr Public API v2 (/api/v2/public/*).
/// </summary>
public class TracearrClient
{
    private const int MaxHistoryPages = 60;
    private const int PageSize = 100;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TracearrClient> _logger;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
        Converters =
        {
            new FlexibleNullableInt64Converter(),
            new FlexibleInt64Converter(),
            new FlexibleNullableInt32Converter()
        }
    };

    public TracearrClient(IHttpClientFactory httpClientFactory, ILogger<TracearrClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private HttpClient CreateClient(string baseUrl, string apiKey)
    {
        var client = _httpClientFactory.CreateClient(nameof(TracearrClient));
        client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    /// <summary>
    /// Tests connectivity to Tracearr and returns the number of users found.
    /// </summary>
    public async Task<(bool Success, string Message, int UserCount)> TestConnectionAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
        {
            return (false, "Tracearr URL and API key are required.", 0);
        }

        try
        {
            var users = await GetUsersAsync(baseUrl, apiKey, cancellationToken).ConfigureAwait(false);
            return (true, $"Connected to Tracearr! Found {users.Count} user(s).", users.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tracearr connection test failed");
            return (false, $"Connection failed: {ex.Message}", 0);
        }
    }

    /// <summary>
    /// Fetches all Tracearr user identities with account correlations (external_user_id).
    /// </summary>
    public async Task<List<TracearrUser>> GetUsersAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(baseUrl, apiKey);
        var results = new List<TracearrUser>();
        string? cursor = null;

        for (var page = 0; page < 20; page++)
        {
            var url = $"api/v2/public/users?pageSize={PageSize}";
            if (!string.IsNullOrEmpty(cursor))
            {
                url += $"&cursor={Uri.EscapeDataString(cursor)}";
            }

            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var body = await response.Content
                .ReadFromJsonAsync<TracearrCursorPage<TracearrUser>>(JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (body?.Data is null || body.Data.Count == 0)
            {
                break;
            }

            results.AddRange(body.Data);
            cursor = body.Meta?.NextCursor;
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }

        return results;
    }

    /// <summary>
    /// Fetches summary stats for a Tracearr user (including top genres).
    /// </summary>
    public async Task<TracearrUserStatsResponse?> GetUserStatsAsync(
        string baseUrl,
        string apiKey,
        string tracearrUserId,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(baseUrl, apiKey);
        var url = $"api/v2/public/users/{Uri.EscapeDataString(tracearrUserId)}/stats";

        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Tracearr GET {Url} returned {Status}", url, response.StatusCode);
            return null;
        }

        return await response.Content
            .ReadFromJsonAsync<TracearrUserStatsResponse>(JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches watch history plays for a Tracearr user within a given year.
    /// </summary>
    public async Task<List<TracearrHistoryItem>> GetUserHistoryForYearAsync(
        string baseUrl,
        string apiKey,
        string tracearrUserId,
        int year,
        string? serverId,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(baseUrl, apiKey);
        var since = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O");
        var until = new DateTimeOffset(year, 12, 31, 23, 59, 59, TimeSpan.Zero).ToString("O");

        var results = new List<TracearrHistoryItem>();
        string? cursor = null;

        for (var page = 0; page < MaxHistoryPages; page++)
        {
            var url =
                $"api/v2/public/history?user_id={Uri.EscapeDataString(tracearrUserId)}" +
                $"&since={Uri.EscapeDataString(since)}" +
                $"&until={Uri.EscapeDataString(until)}" +
                $"&pageSize={PageSize}";

            if (!string.IsNullOrWhiteSpace(serverId))
            {
                url += $"&server_id={Uri.EscapeDataString(serverId.Trim())}";
            }

            if (!string.IsNullOrEmpty(cursor))
            {
                url += $"&cursor={Uri.EscapeDataString(cursor)}";
            }

            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var body = await response.Content
                .ReadFromJsonAsync<TracearrCursorPage<TracearrHistoryItem>>(JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (body?.Data is null || body.Data.Count == 0)
            {
                break;
            }

            results.AddRange(body.Data);
            cursor = body.Meta?.NextCursor;
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }

        return results;
    }
}
