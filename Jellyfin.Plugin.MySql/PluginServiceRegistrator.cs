using Jellyfin.Plugin.MySql.Database;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.MySql;

/// <summary>
/// Registers the plugin's background services with the Jellyfin host.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc/>
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Heals databases written by older plugin builds (user link in the wrong
        // column) once at startup; a no-op on healthy/fresh databases.
        serviceCollection.AddHostedService<UserForeignKeyRepairHostedService>();
    }
}
