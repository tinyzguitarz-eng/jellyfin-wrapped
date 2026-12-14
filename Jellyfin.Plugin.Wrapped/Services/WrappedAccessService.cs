using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wrapped.Services;

/// <summary>
/// Manages per-user channel access (PreferenceKind.EnabledChannels), per-user Wrapped item
/// visibility isolation (PreferenceKind.BlockedTags), and watched-status resets so Wrapped
/// stays pinned on Moonfin and Jellyfin's Latest row.
/// </summary>
public class WrappedAccessService
{
    public const string TagPrefix = "jfwrapped";

    private readonly IUserManager _userManager;
    private readonly IChannelManager _channelManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<WrappedAccessService> _logger;

    public WrappedAccessService(
        IUserManager userManager,
        IChannelManager channelManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ILogger<WrappedAccessService> logger)
    {
        _userManager = userManager;
        _channelManager = channelManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// Returns the pure-alphanumeric lowercase tag used to isolate a user's Wrapped item.
    /// </summary>
    public static string GetUserTag(Guid userId) => $"{TagPrefix}{userId:N}";

    /// <summary>
    /// Computes the updated BlockedTags list for a user, preserving all non-Wrapped tags
    /// and blocking every other user's Wrapped tag so each user only sees their own Wrapped.
    /// </summary>
    public static string[] ComputeUpdatedBlockedTags(
        Guid targetUserId,
        IEnumerable<Guid> allUserIds,
        IEnumerable<string>? existingBlockedTags)
    {
        var preserved = (existingBlockedTags ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t) &&
                        !t.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var otherWrappedTags = allUserIds
            .Where(id => id != targetUserId)
            .Select(GetUserTag)
            .OrderBy(t => t, StringComparer.Ordinal);

        preserved.AddRange(otherWrappedTags);
        return preserved.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Syncs per-user Wrapped privacy tags across all users, optionally grants channel access
    /// to specified users, and refreshes the channel so Jellyfin updates its DB &amp; media sources.
    /// </summary>
    public async Task SyncUserAccessAndPrivacyAsync(
        IEnumerable<string>? grantChannelUserIds,
        string channelName,
        bool refreshChannel,
        CancellationToken cancellationToken)
    {
        var allUsers = _userManager.GetUsers().ToList();
        var allUserIds = allUsers.Select(u => u.Id).ToList();

        // 1. Sync per-user BlockedTags so every user ONLY sees their own Wrapped item
        foreach (var user in allUsers)
        {
            try
            {
                var current = user.GetPreference(PreferenceKind.BlockedTags) ?? [];
                var updated = ComputeUpdatedBlockedTags(user.Id, allUserIds, current);
                if (!current.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                        .SequenceEqual(updated.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
                {
                    user.SetPreference(PreferenceKind.BlockedTags, updated);
                    await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update Wrapped privacy tags for user {Username}", user.Username);
            }
        }

        // 2. Locate our Wrapped channel entity
        Guid? wrappedChannelId = null;
        try
        {
            var channels = await _channelManager.GetChannelsAsync(new ChannelQuery()).ConfigureAwait(false);
            var wrappedChannel = channels.Items.FirstOrDefault(c =>
                string.Equals(c.Name, channelName, StringComparison.OrdinalIgnoreCase));
            wrappedChannelId = wrappedChannel?.Id;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not query channels for '{ChannelName}'", channelName);
        }

        // 3. Grant channel access to target users (fixes Jellyfin 12 hiding Channel Access in UI)
        if (grantChannelUserIds is not null && wrappedChannelId.HasValue)
        {
            var grantList = grantChannelUserIds.ToList();
            if (grantList.Count > 0)
            {
                try
                {
                    var channelId = wrappedChannelId.Value;
                    foreach (var rawId in grantList)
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
        }

        // 4. Refresh channel items & channelmediasourceinfos.json immediately
        if (refreshChannel && wrappedChannelId.HasValue)
        {
            try
            {
                await _channelManager
                    .GetChannelItems(new InternalItemsQuery { ChannelIds = [wrappedChannelId.Value] }, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Channel refresh after Wrapped sync encountered an error");
            }
        }
    }

    /// <summary>
    /// Marks each specified user's Wrapped item as Unplayed (0:00) so it immediately reappears
    /// on Moonfin and Jellyfin's Latest row.
    /// </summary>
    public async Task<int> ResetWatchedStatusForUsersAsync(
        IEnumerable<string> userIds,
        string channelName,
        CancellationToken cancellationToken)
    {
        int resetCount = 0;
        try
        {
            var channels = await _channelManager.GetChannelsAsync(new ChannelQuery()).ConfigureAwait(false);
            var wrappedChannel = channels.Items.FirstOrDefault(c =>
                string.Equals(c.Name, channelName, StringComparison.OrdinalIgnoreCase));

            if (wrappedChannel is null)
            {
                return 0;
            }

            foreach (var rawId in userIds)
            {
                if (!Guid.TryParse(rawId, out var userGuid))
                {
                    continue;
                }

                var user = _userManager.GetUserById(userGuid);
                if (user is null)
                {
                    continue;
                }

                var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
                {
                    ParentId = wrappedChannel.Id
                });

                foreach (var item in items)
                {
                    var data = _userDataManager.GetUserData(user, item);
                    if (data is null)
                    {
                        continue;
                    }

                    data.Played = false;
                    data.PlaybackPositionTicks = 0;
                    data.LastPlayedDate = null;
                    _userDataManager.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserData, cancellationToken);
                    resetCount++;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to reset watched status for Wrapped items");
        }

        return resetCount;
    }
}
