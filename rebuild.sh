#!/bin/sh
# Full plugin rebuild loop: generate migration (if absent), publish, fix ownership.
#   ./rebuild.sh [PluginsDir]
# Reuses an existing Database/Migrations (keeps the deployed migration id);
# delete that folder to force regeneration.
# If PluginsDir is given (e.g. ~/Documents/jellyfin/plugins-mysql), the
# built DLLs are copied there as the final step.
set -e

PLUGINS_DIR="$1"
REGENERATED=0

if [ -d Jellyfin.Plugin.MySql/Database/Migrations ]; then
    echo "==> Migrations already present, skipping regeneration (rm -rf Jellyfin.Plugin.MySql/Database/Migrations to force)"
else
    echo "==> Generating migration"
    ./generate-migration.sh InitialCreate
    REGENERATED=1
fi

echo "==> Publishing plugin"
# sdk='mcr.microsoft.com/dotnet/sdk:10.0'
sdk="$(awk '/FROM .*dotnet.sdk/ {print $2}' Dockerfile)"
docker run --rm -v "$(pwd):/src" -w /src "${sdk}" \
    dotnet publish Jellyfin.Plugin.MySql/Jellyfin.Plugin.MySql.csproj -c Release -o /src/dist

echo "==> Fixing ownership"
sudo chown -R "$USER": Jellyfin.Plugin.MySql dist

if [ -n "$PLUGINS_DIR" ]; then
    echo "==> Deploying DLLs to $PLUGINS_DIR"
    rsync -avpt dist/*.dll "$PLUGINS_DIR"/
fi

echo "==> Done. Migration: $(basename Jellyfin.Plugin.MySql/Database/Migrations/*_InitialCreate.cs .cs)"
if [ "$REGENERATED" = 1 ]; then
    echo "    New migration id! Remember: DROP/CREATE the database (utf8mb4_nopad_bin),"    echo "    reset database.xml + IsStartupWizardCompleted, then restart the container."
fi
