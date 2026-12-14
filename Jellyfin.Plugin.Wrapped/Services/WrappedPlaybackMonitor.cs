using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Services;

/// <summary>
/// Listens for playback stop events on Jellyfin Wrapped videos and resets their watched state
/// back to Unplayed (0:00) when KeepInLatestRow is enabled, keeping Wrapped pinned on
/// Moonfin and Jellyfin's Latest row until the admin hides/unsends it.
/// </summary>
public sealed class WrappedPlaybackMonitor : IHostedService
{
    private readonly ISessionManager _sessionManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<WrappedPlaybackMonitor> _logger;

    public WrappedPlaybackMonitor(
        ISessionManager sessionManager,
        IUserDataManager userDataManager,
        ILogger<WrappedPlaybackMonitor> logger)
    {
        _sessionManager = sessionManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var plugin = Plugin.Instance;
            if (plugin is null || !plugin.Configuration.KeepInLatestRow)
            {
                return;
            }

            var item = e.Item;
            if (item is null || e.Users is null || e.Users.Count == 0)
            {
                return;
            }

            // Identify Wrapped items by their storage path or v2_ external ID
            var wrappedRoot = plugin.WrappedDataPath;
            var isWrappedItem =
                (!string.IsNullOrWhiteSpace(item.Path) && item.Path.StartsWith(wrappedRoot, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(item.ExternalId) && item.ExternalId.StartsWith("v2_", StringComparison.OrdinalIgnoreCase) &&
                 item.Name.Contains("Wrapped", StringComparison.OrdinalIgnoreCase));

            if (!isWrappedItem)
            {
                return;
            }

            foreach (var user in e.Users)
            {
                var userData = _userDataManager.GetUserData(user, item);
                if (userData is null)
                {
                    continue;
                }

                userData.Played = false;
                userData.PlaybackPositionTicks = 0;
                userData.LastPlayedDate = null;
                _userDataManager.SaveUserData(user, item, userData, UserDataSaveReason.UpdateUserData, CancellationToken.None);
                _logger.LogDebug("Reset Wrapped watched state for {Username} to keep it in Latest row.", user.Username);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to auto-reset Wrapped watched state on playback stop");
        }
    }
}
