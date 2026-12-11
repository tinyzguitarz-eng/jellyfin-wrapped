using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Wrapped.Configuration;

/// <summary>
/// Configuration for the Jellyfin Wrapped plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the base URL of the Tracearr instance (e.g. http://tracearr:3000).
    /// </summary>
    public string TracearrUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Tracearr Public API key (trr_pub_...).
    /// </summary>
    public string TracearrApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target year for Wrapped stats. Set to 0 to automatically use the current year.
    /// </summary>
    public int WrappedYear { get; set; } = 0;

    /// <summary>
    /// Gets or sets the display name of the Jellyfin Channel.
    /// </summary>
    public string ChannelName { get; set; } = "Jellyfin Wrapped";

    /// <summary>
    /// Gets or sets how many seconds each stat slide is shown in the generated video.
    /// </summary>
    public int SlideDurationSeconds { get; set; } = 5;

    /// <summary>
    /// Gets or sets the optional Tracearr Server ID to filter history to a specific server.
    /// Leave blank to include all servers associated with the user in Tracearr.
    /// </summary>
    public string TracearrServerId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Jellyfin user IDs (normalized "N" format) selected for Wrapped generation.
    /// </summary>
    public List<string> SelectedUserIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the Jellyfin user IDs (normalized "N" format) whose Wrapped has been explicitly sent/published.
    /// </summary>
    public List<string> PublishedUserIds { get; set; } = [];

    /// <summary>
    /// Gets or sets an optional UTC date/time when generated Wrapped videos for selected users automatically become visible.
    /// </summary>
    public DateTime? ScheduledPublishUtc { get; set; }

    /// <summary>
    /// Gets or sets a version stamp incremented when Wrapped videos or visibility change to bust Jellyfin's channel cache.
    /// </summary>
    public string DataVersion { get; set; } = "1";

    /// <summary>
    /// Returns the effective Wrapped year (resolving 0 to the current UTC year).
    /// </summary>
    public int GetEffectiveYear() => WrappedYear > 2000 ? WrappedYear : DateTime.UtcNow.Year;

    /// <summary>
    /// Normalizes a GUID or user ID string to lowercase 32-char hex ("N" format).
    /// </summary>
    public static string NormalizeUserId(string userId) =>
        Guid.TryParse(userId, out var g) ? g.ToString("N") : userId.Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();

    /// <summary>
    /// Normalizes a GUID to lowercase 32-char hex ("N" format).
    /// </summary>
    public static string NormalizeUserId(Guid userId) => userId.ToString("N");

    /// <summary>
    /// Returns true if the given user is allowed to see their Wrapped right now
    /// (either explicitly sent or past the scheduled publish time for a selected user).
    /// </summary>
    public bool IsUserPublished(string userId, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        var normalized = NormalizeUserId(userId);
        if (PublishedUserIds.Any(id => string.Equals(NormalizeUserId(id), normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var now = utcNow ?? DateTime.UtcNow;
        if (ScheduledPublishUtc.HasValue && now >= ScheduledPublishUtc.Value)
        {
            return SelectedUserIds.Count == 0
                || SelectedUserIds.Any(id => string.Equals(NormalizeUserId(id), normalized, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    /// <summary>
    /// Returns true if the given user is allowed to see their Wrapped right now.
    /// </summary>
    public bool IsUserPublished(Guid userId, DateTime? utcNow = null) =>
        IsUserPublished(NormalizeUserId(userId), utcNow);
}
