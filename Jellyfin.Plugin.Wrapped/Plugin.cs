using System.Globalization;
using Jellyfin.Plugin.Wrapped.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Wrapped;

/// <summary>
/// Main entry point for the Jellyfin Wrapped plugin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        AppPaths = applicationPaths;
        Instance = this;
    }

    /// <summary>
    /// Gets the Jellyfin application paths.
    /// </summary>
    public IApplicationPaths AppPaths { get; }

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Jellyfin Wrapped";

    /// <inheritdoc />
    public override string Description =>
        "Generates personalized per-user Jellyfin Wrapped videos powered by Tracearr and surfaces them as a native Jellyfin Channel.";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("7f4c8b12-9a3d-4e61-b8f5-2d1c9e40a6b3");

    /// <summary>
    /// Gets the directory where generated Wrapped assets (videos, posters, stats) are stored.
    /// </summary>
    public string WrappedDataPath => Path.Combine(DataFolderPath, "wrapped");

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace)
            }
        ];
    }
}
