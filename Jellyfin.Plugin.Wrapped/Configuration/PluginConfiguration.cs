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
    /// Gets or sets a version stamp incremented when Wrapped videos are regenerated to bust Jellyfin's channel cache.
    /// </summary>
    public string DataVersion { get; set; } = "1";

    /// <summary>
    /// Returns the effective Wrapped year (resolving 0 to the current UTC year).
    /// </summary>
    public int GetEffectiveYear() => WrappedYear > 2000 ? WrappedYear : DateTime.UtcNow.Year;
}
