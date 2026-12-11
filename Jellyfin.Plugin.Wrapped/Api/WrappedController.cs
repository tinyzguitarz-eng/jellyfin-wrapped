using System.Globalization;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Api;

/// <summary>
/// Admin & media helper endpoints for the Jellyfin Wrapped plugin.
/// </summary>
[ApiController]
[Route("JellyfinWrapped")]
public class WrappedController : ControllerBase
{
    private readonly TracearrClient _tracearrClient;
    private readonly WrappedVideoGenerator _videoGenerator;
    private readonly IUserManager _userManager;
    private readonly IChannelManager _channelManager;
    private readonly ILogger<WrappedController> _logger;

    public WrappedController(
        TracearrClient tracearrClient,
        WrappedVideoGenerator videoGenerator,
        IUserManager userManager,
        IChannelManager channelManager,
        ILogger<WrappedController> logger)
    {
        _tracearrClient = tracearrClient;
        _videoGenerator = videoGenerator;
        _userManager = userManager;
        _channelManager = channelManager;
        _logger = logger;
    }

    /// <summary>
    /// Lists all Jellyfin users along with their Wrapped selection, generation, and send/visibility status.
    /// </summary>
    [HttpGet("Users")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> GetUsersStatus(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        var year = config?.GetEffectiveYear() ?? DateTime.UtcNow.Year;
        var selectedSet = (config?.SelectedUserIds ?? [])
            .Select(PluginConfiguration.NormalizeUserId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var publishedSet = (config?.PublishedUserIds ?? [])
            .Select(PluginConfiguration.NormalizeUserId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var users = _userManager.GetUsers().OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).ToList();
        var items = new List<object>(users.Count);

        foreach (var user in users)
        {
            var normId = PluginConfiguration.NormalizeUserId(user.Id);
            var videoExists = System.IO.File.Exists(WrappedVideoGenerator.GetVideoPath(year, user.Id));
            var stats = videoExists
                ? await _videoGenerator.ReadCachedStatsAsync(year, user.Id, cancellationToken).ConfigureAwait(false)
                : null;

            var explicitlySent = publishedSet.Contains(normId);
            var canSeeNow = videoExists && (config?.IsUserPublished(user.Id) ?? false);

            items.Add(new
            {
                id = normId,
                username = user.Username,
                selected = selectedSet.Contains(normId),
                generated = videoExists,
                published = explicitlySent,
                canSeeNow,
                plays = stats?.TotalPlays ?? 0,
                hours = stats?.TotalHours ?? 0,
                generatedAt = stats?.GeneratedAt
            });
        }

        return Ok(new
        {
            year,
            scheduledPublishUtc = config?.ScheduledPublishUtc,
            users = items
        });
    }

    /// <summary>
    /// Tests connectivity to the configured (or supplied) Tracearr instance.
    /// </summary>
    [HttpPost("TestConnection")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> TestConnection(
        [FromBody] TestConnectionRequest? request,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        var url = !string.IsNullOrWhiteSpace(request?.TracearrUrl) ? request.TracearrUrl : config?.TracearrUrl ?? string.Empty;
        var key = !string.IsNullOrWhiteSpace(request?.TracearrApiKey) ? request.TracearrApiKey : config?.TracearrApiKey ?? string.Empty;

        var (success, message, userCount) = await _tracearrClient
            .TestConnectionAsync(url, key, cancellationToken)
            .ConfigureAwait(false);

        return Ok(new { success, message, userCount });
    }

    /// <summary>
    /// Generates Wrapped videos for the specified (or configured selected) Jellyfin users.
    /// Does not automatically send/publish them to users who haven't been sent yet.
    /// </summary>
    [HttpPost("Regenerate")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> RegenerateSelected(
        [FromBody] UserSelectionRequest? request,
        CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null ||
            string.IsNullOrWhiteSpace(config.TracearrUrl) ||
            string.IsNullOrWhiteSpace(config.TracearrApiKey))
        {
            return BadRequest(new { success = false, message = "Save your Tracearr URL and API key first." });
        }

        // Persist updated user selection if provided by the UI
        if (request?.UserIds is not null)
        {
            config.SelectedUserIds = request.UserIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(PluginConfiguration.NormalizeUserId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var selectedSet = config.SelectedUserIds
            .Select(PluginConfiguration.NormalizeUserId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (selectedSet.Count == 0)
        {
            return BadRequest(new { success = false, message = "Select at least one user before generating." });
        }

        var year = config.GetEffectiveYear();
        var targetUsers = _userManager.GetUsers()
            .Where(u => selectedSet.Contains(PluginConfiguration.NormalizeUserId(u.Id)))
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tracearrUsers = await _tracearrClient
            .GetUsersAsync(config.TracearrUrl, config.TracearrApiKey, cancellationToken)
            .ConfigureAwait(false);

        int generated = 0;
        var results = new List<object>();

        foreach (var user in targetUsers)
        {
            try
            {
                var stats = await _videoGenerator
                    .GenerateForUserAsync(user.Id, user.Username, year, tracearrUsers, cancellationToken)
                    .ConfigureAwait(false);
                generated++;
                results.Add(new
                {
                    username = user.Username,
                    matchedTracearr = stats.TracearrUserId is not null,
                    plays = stats.TotalPlays,
                    hours = stats.TotalHours,
                    visibleNow = config.IsUserPublished(user.Id)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to generate Wrapped for {Username}", user.Username);
                results.Add(new
                {
                    username = user.Username,
                    error = ex.Message
                });
            }
        }

        config.DataVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        plugin.SaveConfiguration();

        return Ok(new
        {
            success = true,
            year,
            generated,
            totalSelected = targetUsers.Count,
            message = $"Generated {generated}/{targetUsers.Count} Wrapped video(s). Users won't see them until you click Send or your scheduled send time arrives.",
            users = results
        });
    }

    /// <summary>
    /// Controls when selected users can see their Wrapped (send now, unsend/hide, or schedule a future UTC date/time).
    /// </summary>
    [HttpPost("Publish")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> Publish([FromBody] PublishRequest request, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null)
        {
            return BadRequest(new { success = false, message = "Plugin configuration is unavailable." });
        }

        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        var year = config.GetEffectiveYear();

        if (action == "schedule")
        {
            if (request.UserIds is not null)
            {
                config.SelectedUserIds = request.UserIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(PluginConfiguration.NormalizeUserId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            config.ScheduledPublishUtc = request.ScheduledPublishUtc.HasValue
                ? DateTime.SpecifyKind(request.ScheduledPublishUtc.Value.ToUniversalTime(), DateTimeKind.Utc)
                : null;
            config.DataVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            plugin.SaveConfiguration();

            if (config.ScheduledPublishUtc.HasValue && config.SelectedUserIds.Count > 0)
            {
                await EnsureChannelAccessForUsersAsync(config.SelectedUserIds, config.ChannelName).ConfigureAwait(false);
            }

            return Ok(new
            {
                success = true,
                scheduledPublishUtc = config.ScheduledPublishUtc,
                message = config.ScheduledPublishUtc.HasValue
                    ? $"Scheduled Wrapped to become visible on {config.ScheduledPublishUtc.Value:u}."
                    : "Cleared scheduled send date/time."
            });
        }

        var targetIds = (request.UserIds ?? config.SelectedUserIds)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(PluginConfiguration.NormalizeUserId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targetIds.Count == 0)
        {
            return BadRequest(new { success = false, message = "Select at least one user first." });
        }

        var publishedSet = config.PublishedUserIds
            .Select(PluginConfiguration.NormalizeUserId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (action == "send")
        {
            int sentCount = 0;
            int missingCount = 0;
            var sentIds = new List<string>();
            foreach (var normId in targetIds)
            {
                if (Guid.TryParse(normId, out var g) && System.IO.File.Exists(WrappedVideoGenerator.GetVideoPath(year, g)))
                {
                    publishedSet.Add(normId);
                    sentIds.Add(normId);
                    sentCount++;
                }
                else
                {
                    missingCount++;
                }
            }

            config.PublishedUserIds = publishedSet.ToList();
            config.DataVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            plugin.SaveConfiguration();

            if (sentIds.Count > 0)
            {
                await EnsureChannelAccessForUsersAsync(sentIds, config.ChannelName).ConfigureAwait(false);
            }

            var msg = $"Sent Wrapped to {sentCount} user(s) — channel access enabled and now visible in Jellyfin & Moonfin.";
            if (missingCount > 0)
            {
                msg += $" ({missingCount} selected user(s) have not been generated yet and were skipped.)";
            }

            return Ok(new { success = true, sentCount, missingCount, message = msg });
        }

        if (action == "unsend")
        {
            int hiddenCount = 0;
            foreach (var normId in targetIds)
            {
                if (publishedSet.Remove(normId))
                {
                    hiddenCount++;
                }
            }

            config.PublishedUserIds = publishedSet.ToList();
            config.DataVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            plugin.SaveConfiguration();

            return Ok(new
            {
                success = true,
                hiddenCount,
                message = $"Hidden Wrapped for {hiddenCount} user(s)."
            });
        }

        return BadRequest(new { success = false, message = "Unknown action. Expected 'send', 'unsend', or 'schedule'." });
    }

    /// <summary>
    /// Ensures each target user has permission to see the Jellyfin Wrapped channel in Jellyfin 12
    /// (since Jellyfin 12 hides the Channel Access checkboxes in the Web UI when EnableAllChannels is false).
    /// </summary>
    private async Task EnsureChannelAccessForUsersAsync(IEnumerable<string> userIds, string channelName)
    {
        try
        {
            var channels = await _channelManager.GetChannelsAsync(new ChannelQuery()).ConfigureAwait(false);
            var wrappedChannel = channels.Items.FirstOrDefault(c =>
                string.Equals(c.Name, channelName, StringComparison.OrdinalIgnoreCase));

            if (wrappedChannel is null)
            {
                _logger.LogWarning("Could not find channel '{ChannelName}' to grant user access.", channelName);
                return;
            }

            var channelId = wrappedChannel.Id;
            foreach (var rawId in userIds)
            {
                if (!Guid.TryParse(rawId, out var userGuid))
                {
                    continue;
                }

                var user = _userManager.GetUserById(userGuid);
                if (user is null || user.HasPermission(PermissionKind.EnableAllChannels))
                {
                    continue;
                }

                var enabled = user.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).ToList();
                if (!enabled.Contains(channelId))
                {
                    enabled.Add(channelId);
                    user.SetPreference(PreferenceKind.EnabledChannels, enabled.ToArray());
                    await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
                    _logger.LogInformation("Granted '{ChannelName}' channel access to user {Username}", channelName, user.Username);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to auto-grant channel access for Wrapped channel");
        }
    }

    /// <summary>
    /// Serves a user's generated Wrapped poster image.
    /// </summary>
    [HttpGet("Poster/{year:int}/{userId:guid}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetPoster(int year, Guid userId)
    {
        var path = WrappedVideoGenerator.GetPosterPath(year, userId);
        if (!System.IO.File.Exists(path))
        {
            return NotFound();
        }

        return PhysicalFile(path, "image/png");
    }

    public class TestConnectionRequest
    {
        public string? TracearrUrl { get; set; }

        public string? TracearrApiKey { get; set; }
    }

    public class UserSelectionRequest
    {
        public List<string>? UserIds { get; set; }
    }

    public class PublishRequest
    {
        public string? Action { get; set; }

        public List<string>? UserIds { get; set; }

        public DateTime? ScheduledPublishUtc { get; set; }
    }
}
