using System.Globalization;
using Jellyfin.Plugin.Wrapped.Configuration;
using Jellyfin.Plugin.Wrapped.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Api;

/// <summary>
/// Admin &amp; media helper endpoints for the Jellyfin Wrapped plugin.
/// </summary>
[ApiController]
[Route("JellyfinWrapped")]
public class WrappedController : ControllerBase
{
    private readonly TracearrClient _tracearrClient;
    private readonly WrappedVideoGenerator _videoGenerator;
    private readonly IUserManager _userManager;
    private readonly WrappedAccessService _accessService;
    private readonly ILogger<WrappedController> _logger;

    public WrappedController(
        TracearrClient tracearrClient,
        WrappedVideoGenerator videoGenerator,
        IUserManager userManager,
        WrappedAccessService accessService,
        ILogger<WrappedController> logger)
    {
        _tracearrClient = tracearrClient;
        _videoGenerator = videoGenerator;
        _userManager = userManager;
        _accessService = accessService;
        _logger = logger;
    }

    /// <summary>
    /// Lists all Jellyfin users along with their Wrapped selection, generation, send status,
    /// per-user enabled cards, global theme settings, and card/font catalogs.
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
                generatedAt = stats?.GeneratedAt,
                enabledCards = config?.GetEnabledCardsForUser(user.Id) ?? [.. WrappedCardKeys.All]
            });
        }

        return Ok(new
        {
            year,
            scheduledPublishUtc = config?.ScheduledPublishUtc,
            theme = config?.Theme ?? new WrappedThemeSettings(),
            activeThemeId = config?.ActiveThemeId,
            customThemes = config?.CustomThemes ?? [],
            availableFonts = WrappedVideoGenerator.AvailableFonts,
            cardCatalog = WrappedCardKeys.Catalog.Select(c => new
            {
                key = c.Key,
                label = c.Label,
                description = c.Description
            }),
            users = items
        });
    }

    /// <summary>
    /// Renders a live PNG preview of any card/slide using the user's cached stats (or sample data)
    /// and the supplied theme customization.
    /// </summary>
    [HttpPost("PreviewSlide")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> PreviewSlide(
        [FromBody] PreviewSlideRequest request,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        var year = config?.GetEffectiveYear() ?? DateTime.UtcNow.Year;
        var slideKey = string.IsNullOrWhiteSpace(request.SlideKey) ? WrappedCardKeys.Intro : request.SlideKey.Trim();

        Models.UserWrappedStats? stats = null;
        string username = "Viewer";
        Guid userGuid = Guid.Empty;

        if (!string.IsNullOrWhiteSpace(request.UserId) && Guid.TryParse(request.UserId, out userGuid))
        {
            var user = _userManager.GetUserById(userGuid);
            if (user is not null)
            {
                username = user.Username;
            }

            stats = await _videoGenerator.ReadCachedStatsAsync(year, userGuid, cancellationToken).ConfigureAwait(false);
        }

        var usingSample = stats is null;
        stats ??= WrappedVideoGenerator.BuildSampleStats(userGuid, username, year);

        var theme = request.Theme ?? config?.Theme ?? new WrappedThemeSettings();
        var pngBytes = _videoGenerator.RenderSlidePreviewPng(stats, slideKey, theme, 960);

        Response.Headers["X-Wrapped-Preview-Source"] = usingSample ? "sample" : "cached";
        return File(pngBytes, "image/png");
    }

    /// <summary>
    /// Saves global slide theme customization settings (and updates the active custom theme if one is selected).
    /// </summary>
    [HttpPost("SaveTheme")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveTheme([FromBody] SaveThemeRequest request)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null)
        {
            return BadRequest(new { success = false, message = "Plugin configuration is unavailable." });
        }

        var theme = request.Theme ?? new WrappedThemeSettings();
        config.Theme = theme;
        config.ActiveThemeId = string.IsNullOrWhiteSpace(request.ActiveThemeId) ? null : request.ActiveThemeId.Trim();

        string? updatedName = null;
        if (!string.IsNullOrWhiteSpace(config.ActiveThemeId))
        {
            var existing = config.CustomThemes.FirstOrDefault(t =>
                string.Equals(t.Id, config.ActiveThemeId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Theme = CloneTheme(theme);
                updatedName = existing.Name;
            }
        }

        plugin.SaveConfiguration();

        return Ok(new
        {
            success = true,
            theme = config.Theme,
            activeThemeId = config.ActiveThemeId,
            customThemes = config.CustomThemes,
            message = updatedName is not null
                ? $"Saved changes to custom theme \"{updatedName}\" and set it as active."
                : "Saved active theme settings. Regenerate user videos to apply the new style."
        });
    }

    /// <summary>
    /// Saves the current theme settings as a new named custom theme preset and sets it active.
    /// </summary>
    [HttpPost("SaveThemeAs")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveThemeAs([FromBody] SaveThemeAsRequest request)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null)
        {
            return BadRequest(new { success = false, message = "Plugin configuration is unavailable." });
        }

        var name = (request.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { success = false, message = "Enter a name for the custom theme." });
        }

        var theme = CloneTheme(request.Theme ?? new WrappedThemeSettings());
        var existing = config.CustomThemes.FirstOrDefault(t =>
            string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

        SavedThemePreset saved;
        if (existing is not null)
        {
            existing.Name = name;
            existing.Theme = CloneTheme(theme);
            saved = existing;
        }
        else
        {
            saved = new SavedThemePreset
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = name,
                Theme = CloneTheme(theme)
            };
            config.CustomThemes.Add(saved);
        }

        config.Theme = CloneTheme(theme);
        config.ActiveThemeId = saved.Id;
        plugin.SaveConfiguration();

        return Ok(new
        {
            success = true,
            theme = config.Theme,
            activeThemeId = config.ActiveThemeId,
            customThemes = config.CustomThemes,
            message = $"Saved custom theme \"{saved.Name}\" and set it as active."
        });
    }

    /// <summary>
    /// Deletes a saved custom theme preset by ID.
    /// </summary>
    [HttpDelete("CustomThemes/{id}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult DeleteCustomTheme(string id)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null)
        {
            return BadRequest(new { success = false, message = "Plugin configuration is unavailable." });
        }

        var removed = config.CustomThemes.RemoveAll(t =>
            string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

        if (string.Equals(config.ActiveThemeId, id, StringComparison.OrdinalIgnoreCase))
        {
            config.ActiveThemeId = null;
        }

        plugin.SaveConfiguration();

        return Ok(new
        {
            success = removed > 0,
            activeThemeId = config.ActiveThemeId,
            customThemes = config.CustomThemes,
            message = removed > 0 ? "Deleted custom theme." : "Custom theme not found."
        });
    }

    private static WrappedThemeSettings CloneTheme(WrappedThemeSettings src) => new()
    {
        FontFamily = src.FontFamily,
        TextColor = src.TextColor,
        SecondaryTextColor = src.SecondaryTextColor,
        AccentColor = src.AccentColor,
        BackgroundStyle = src.BackgroundStyle,
        BackgroundColorStart = src.BackgroundColorStart,
        BackgroundColorEnd = src.BackgroundColorEnd,
        ShowAccentGlow = src.ShowAccentGlow,
        AnimationStyle = src.AnimationStyle,
        TransitionStyle = src.TransitionStyle
    };

    /// <summary>
    /// Saves which cards/slides are enabled for a specific user (or applies to all users).
    /// </summary>
    [HttpPost("UserCards")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SaveUserCards([FromBody] SaveUserCardsRequest request)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null)
        {
            return BadRequest(new { success = false, message = "Plugin configuration is unavailable." });
        }

        var cards = request.EnabledCards ?? [];
        if (cards.Count == 0)
        {
            return BadRequest(new { success = false, message = "Select at least one card to include." });
        }

        if (request.ApplyToAll)
        {
            var allUsers = _userManager.GetUsers().ToList();
            foreach (var user in allUsers)
            {
                config.SetEnabledCardsForUser(PluginConfiguration.NormalizeUserId(user.Id), cards);
            }

            plugin.SaveConfiguration();
            return Ok(new
            {
                success = true,
                message = $"Applied {cards.Count} selected card(s) to all {allUsers.Count} user(s)."
            });
        }

        if (string.IsNullOrWhiteSpace(request.UserId))
        {
            return BadRequest(new { success = false, message = "UserId is required." });
        }

        config.SetEnabledCardsForUser(request.UserId, cards);
        plugin.SaveConfiguration();

        return Ok(new
        {
            success = true,
            userId = PluginConfiguration.NormalizeUserId(request.UserId),
            enabledCards = config.GetEnabledCardsForUser(request.UserId),
            message = $"Saved {cards.Count} card(s) for user."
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

        await _accessService
            .SyncUserAccessAndPrivacyAsync(null, config.ChannelName, refreshChannel: true, cancellationToken)
            .ConfigureAwait(false);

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

            await _accessService
                .SyncUserAccessAndPrivacyAsync(
                    config.ScheduledPublishUtc.HasValue ? config.SelectedUserIds : null,
                    config.ChannelName,
                    refreshChannel: true,
                    cancellationToken)
                .ConfigureAwait(false);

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

            await _accessService
                .SyncUserAccessAndPrivacyAsync(sentIds, config.ChannelName, refreshChannel: true, cancellationToken)
                .ConfigureAwait(false);

            if (config.KeepInLatestRow && sentIds.Count > 0)
            {
                await _accessService
                    .ResetWatchedStatusForUsersAsync(sentIds, config.ChannelName, cancellationToken)
                    .ConfigureAwait(false);
            }

            var msg = $"Sent Wrapped to {sentCount} user(s) — channel refreshed and ready to play in Jellyfin & Moonfin.";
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

            await _accessService
                .SyncUserAccessAndPrivacyAsync(null, config.ChannelName, refreshChannel: true, cancellationToken)
                .ConfigureAwait(false);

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
    /// Resets the watched status (marks Unplayed at 0:00) for selected users so their Wrapped
    /// immediately reappears on Moonfin and Jellyfin's Latest row.
    /// </summary>
    [HttpPost("ResetWatched")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> ResetWatched(
        [FromBody] UserSelectionRequest? request,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return BadRequest(new { success = false, message = "Plugin configuration is unavailable." });
        }

        var targetIds = (request?.UserIds ?? config.SelectedUserIds)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(PluginConfiguration.NormalizeUserId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targetIds.Count == 0)
        {
            return BadRequest(new { success = false, message = "Select at least one user first." });
        }

        var count = await _accessService
            .ResetWatchedStatusForUsersAsync(targetIds, config.ChannelName, cancellationToken)
            .ConfigureAwait(false);

        return Ok(new
        {
            success = true,
            resetCount = count,
            message = $"Reset watched status to Unplayed for {count} Wrapped item(s) — they will now appear on the Latest row again."
        });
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

    public class PreviewSlideRequest
    {
        public string? UserId { get; set; }

        public string? SlideKey { get; set; }

        public WrappedThemeSettings? Theme { get; set; }
    }

    public class SaveUserCardsRequest
    {
        public string? UserId { get; set; }

        public List<string>? EnabledCards { get; set; }

        public bool ApplyToAll { get; set; }
    }

    public class SaveThemeRequest
    {
        public string? ActiveThemeId { get; set; }

        public WrappedThemeSettings? Theme { get; set; }
    }

    public class SaveThemeAsRequest
    {
        public string? Name { get; set; }

        public WrappedThemeSettings? Theme { get; set; }
    }
}
