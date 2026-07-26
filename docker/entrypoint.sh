#!/bin/bash
# Adapted from JPVenson/Jellyfin.Pgsql (GPL-3.0).

# Refresh the plugin in the config volume on every start
rm -rf /config/plugins/MySQL
mkdir -p /config/plugins/MySQL
cp -r /jellyfin-mysql/plugin/* /config/plugins/MySQL/

# Create database.xml if it doesn't exist
if [ ! -f /config/config/database.xml ]; then
    mkdir -p /config/config
    cp /jellyfin-mysql/database.xml /config/config/database.xml
fi

# Check database.xml is configured for this plugin
ConfiguredPluginName="$(xmlstarlet select -t -m '//DatabaseConfigurationOptions/CustomProviderOptions/PluginName' -v . -n /config/config/database.xml)"
if [ "${ConfiguredPluginName}" != "MySQL" ]; then
    echo "Plugin name in database.xml is not set to MySQL. abort."
    exit 2
fi

# Connection settings are read by the provider straight from the
# environment; fail fast if they are missing.
if [ -z "${MYSQL_HOST}" ] || [ -z "${MYSQL_PASSWORD}" ]; then
    echo "MySQL connection variables unset. Please set 'MYSQL_HOST' 'MYSQL_PORT' 'MYSQL_DB' 'MYSQL_USER' and 'MYSQL_PASSWORD', then restart."
    exit 3
fi

# Run original Jellyfin entrypoint
exec /jellyfin/jellyfin "$@"
