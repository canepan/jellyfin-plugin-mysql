# Build the plugin and bake it into the official Jellyfin image.
#
#   docker build -t jellyfin-mysql:10.11 .
#
# Generate EF Core migrations BEFORE building (they compile into the DLL):
#   ./generate-migration.sh InitialCreate
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

COPY Jellyfin.Plugin.MySql/ ./Jellyfin.Plugin.MySql/
RUN dotnet publish Jellyfin.Plugin.MySql/Jellyfin.Plugin.MySql.csproj -c Release -o /out

# --- final image: official Jellyfin + plugin + mariadb client tools ---
FROM jellyfin/jellyfin:10.11

# mariadb-dump/mariadb are used by the provider's backup/restore support;
# xmlstarlet is used by the entrypoint to sanity-check database.xml
RUN apt-get update \
 && apt-get install -y --no-install-recommends mariadb-client xmlstarlet \
 && apt-get clean && rm -rf /var/lib/apt/lists/*

COPY --from=build /out/ /jellyfin-mysql/plugin/
COPY docker/database.xml /jellyfin-mysql/database.xml
COPY docker/entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh

ENTRYPOINT ["/entrypoint.sh"]
