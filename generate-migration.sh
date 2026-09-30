#!/bin/sh
# Generate an EF Core migration inside docker (no .NET needed on the host).
#   ./generate-migration.sh InitialCreate
set -e
NAME="${1:?usage: ./generate-migration.sh <MigrationName>}"

docker run --rm -v "$(pwd):/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 sh -c "
    dotnet tool install --global dotnet-ef --version 10.0.11 >/dev/null &&
    export PATH=\"\$PATH:/root/.dotnet/tools\" &&
    dotnet restore Jellyfin.Plugin.MySql &&
    dotnet ef migrations add '$NAME' \
        --project Jellyfin.Plugin.MySql \
        --output-dir Database/Migrations \
        -- --migration-provider Jellyfin-MySql"
