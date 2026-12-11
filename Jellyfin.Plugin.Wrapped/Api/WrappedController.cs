using System.Globalization;
using Jellyfin.Plugin.Wrapped.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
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
    private readonly ILogger<WrappedController> _logger;

    public WrappedController(
        TracearrClient tracearrClient,
        WrappedVideoGenerator videoGenerator,
        IUserManager userManager,
        ILogger<WrappedController> logger)
    {
        _tracearrClient = tracearrClient;
        _videoGenerator = videoGenerator;
        _userManager = userManager;
        _logger = logger;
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
    /// Regenerates Wrapped videos for all Jellyfin users immediately.
    /// </summary>
    [HttpPost("Regenerate")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> RegenerateAll(CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null ||
            string.IsNullOrWhiteSpace(config.TracearrUrl) ||
            string.IsNullOrWhiteSpace(config.TracearrApiKey))
        {
            return BadRequest(new { success = false, message = "Save your Tracearr URL and API key first." });
        }

        var year = config.GetEffectiveYear();
        var users = _userManager.GetUsers().ToList();
        var tracearrUsers = await _tracearrClient
            .GetUsersAsync(config.TracearrUrl, config.TracearrApiKey, cancellationToken)
            .ConfigureAwait(false);

        int generated = 0;
        var results = new List<object>();

        foreach (var user in users)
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
                    hours = stats.TotalHours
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
            totalUsers = users.Count,
            users = results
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
}
