#!/bin/sh
# Generate an EF Core migration inside docker (no .NET needed on the host).
#   ./generate-migration.sh InitialCreate
#
# The Oracle MySQL provider detects the server version itself, so MYSQL_*
# must point at a reachable MySQL 8.0+ server if the tooling needs to connect.
set -e
NAME="${1:?usage: ./generate-migration.sh <MigrationName>}"

docker run --rm -v "$(pwd):/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 sh -c "
    dotnet restore Jellyfin.Plugin.MySql/Jellyfin.Plugin.MySql.csproj >/dev/null &&
    dotnet tool install --global dotnet-ef --version 10.0.11 >/dev/null &&
    export PATH=\"\$PATH:/root/.dotnet/tools\" &&
    dotnet ef migrations add '$NAME' \
        --project Jellyfin.Plugin.MySql \
        --output-dir Database/Migrations \
        -- --migration-provider Jellyfin-MySql"
