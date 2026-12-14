using Jellyfin.Plugin.Wrapped.Channels;
using Jellyfin.Plugin.Wrapped.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Wrapped;

/// <summary>
/// Registers plugin services into Jellyfin's DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<TracearrClient>();
        serviceCollection.AddSingleton<WrappedStatsService>();
        serviceCollection.AddSingleton<WrappedVideoGenerator>();
        serviceCollection.AddSingleton<WrappedAccessService>();
        serviceCollection.AddSingleton<IChannel, WrappedChannel>();
        serviceCollection.AddHostedService<WrappedPlaybackMonitor>();
    }
}
