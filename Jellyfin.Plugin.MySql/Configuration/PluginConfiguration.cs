using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MySql.Configuration;

/// <summary>
/// Plugin configuration for the MySQL database provider.
/// Connection settings come from environment variables (MYSQL_*),
/// this class exists for plugin framework compatibility.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
}
