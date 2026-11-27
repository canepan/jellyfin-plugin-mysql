# Jellyfin MySQL Database Provider

Experimental database provider plugin that lets **stock Jellyfin 12** use a
**MySQL** server instead of the default SQLite database.

Modeled on [JPVenson/Jellyfin.Pgsql](https://github.com/JPVenson/Jellyfin.Pgsql)
(the reference implementation for Jellyfin's experimental external-database
support), using Oracle's official
[MySql.EntityFrameworkCore](https://dev.mysql.com/doc/connector-net/en/connector-net-efcore/overview.html)
EF Core provider.

> **Status: experimental.** Built and tested against Jellyfin **12.1.0**.
> The plugin embeds EF Core migrations generated for that exact server
> version — do not use it with other versions without rebuilding.

> **Breaking changes in 2.0.0.** Jellyfin 12 requires EF Core 10, and no
> EF10 build of the previously used Pomelo provider exists (see
> [Upgrading from 1.x](#upgrading-from-1x)). The switch to Oracle's provider
> brings two consequences:
>
> - **MariaDB is no longer supported.** The provider only supports MySQL 8.0+.
> - **Indexed string columns are length-bounded.** See
>   [Schema notes](#schema-notes).

## Requirements

- Docker (all build steps run in containers; no .NET SDK needed on the host)
- A MySQL 8.0+ server (Galera clusters work; point the connection at a single
  node or a VIP)
- Jellyfin 12.1.0 (pin the image tag; do not use a floating `:12.1`)

## Build

All commands run from the repository root.

### 1. Generate the EF Core migrations (first time only)

The migrations create Jellyfin's schema on MySQL and are compiled into the
plugin DLL. Without them the provider creates no tables.

```bash
./generate-migration.sh InitialCreate
sudo chown -R "$USER": Jellyfin.Plugin.MySql   # files are written by the container as root
```

### 2. Build the plugin

```bash
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet publish Jellyfin.Plugin.MySql/Jellyfin.Plugin.MySql.csproj -c Release -o /src/dist
sudo chown -R "$USER": dist
```

`dist/` now contains `Jellyfin.Plugin.MySql.dll` plus its dependencies
(`MySql.EntityFrameworkCore.dll`, `MySql.Data.dll`, ...).

Alternative: `docker build -t jellyfin-mysql:12.1 .` produces a ready-to-run
image based on `jellyfin/jellyfin:12.1` with the plugin pre-installed and an
entrypoint that re-installs it on every start (see `docker/entrypoint.sh`).

## Deploy (stock Jellyfin image)

### 1. Prepare the database

```sql
CREATE DATABASE jellyfin CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin;
CREATE USER 'jellyfin'@'%' IDENTIFIED BY 'your_password';
GRANT ALL PRIVILEGES ON jellyfin.* TO 'jellyfin'@'%';
```

Use `utf8mb4_nopad_bin` (MySQL 8.0), matching the collation the plugin applies
to its own schema — a NO PAD binary collation makes string comparison behave
exactly like SQLite's `BINARY` collation (case-sensitive *and*
trailing-space-sensitive), which the existing Jellyfin data depends on.

### 2. Install the plugin

Copy the contents of `dist/` into a folder named `MySQL` inside Jellyfin's
plugins directory, and add a `meta.json` so the plugin manager does not
remove the folder as a broken install:

```bash
mkdir -p /path/to/jellyfin/config/plugins/MySQL
cp dist/* /path/to/jellyfin/config/plugins/MySQL/
cp meta.json.example /path/to/jellyfin/config/plugins/MySQL/meta.json
```

With docker compose, a read-only bind mount protects it from deletion:

```yaml
    volumes:
      - ./plugins-mysql:/config/plugins/MySQL:ro
```

**Important:** the folder name must start with the `PluginName` configured
in `database.xml` (`MySQL` below), and the DLLs must sit directly in that
folder, not in a subdirectory.

### 3. Configure `database.xml`

Create/replace `<jellyfin config dir>/config/database.xml` (in the official
docker image the config dir is `/config/config`):

```xml
<?xml version="1.0" encoding="utf-8"?>
<DatabaseConfigurationOptions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <DatabaseType>PLUGIN_PROVIDER</DatabaseType>
  <CustomProviderOptions>
    <PluginAssembly>Jellyfin.Plugin.MySql.dll</PluginAssembly>
    <PluginName>MySQL</PluginName>
    <ConnectionString>Server=192.168.19.250;Port=13306;Database=jellyfin;User ID=jellyfin;Password=your_password;Character Set=utf8mb4</ConnectionString>
  </CustomProviderOptions>
  <LockingBehavior>NoLock</LockingBehavior>
</DatabaseConfigurationOptions>
```

Notes:

- `DatabaseType` must be the literal `PLUGIN_PROVIDER` — it is the keyword
  that makes Jellyfin load an external provider assembly. Any other value is
  looked up in the built-in provider list (SQLite only).
- `PluginName` selects the plugin **folder** (prefix match); `PluginAssembly`
  is the DLL file name inside it.
- If `ConnectionString` is empty, the provider falls back to environment
  variables: `MYSQL_HOST`, `MYSQL_PORT`, `MYSQL_DB`, `MYSQL_USER`,
  `MYSQL_PASSWORD`, `MYSQL_SSLMODE`, `MYSQL_COMMAND_TIMEOUT`.
- `MYSQL_SSLMODE` accepts MySql.Data's names — `Disabled`, `Preferred`,
  `Required`, `VerifyCA`, `VerifyFull` (case-insensitive; `none` is accepted
  as a synonym for `Disabled`).
- The provider detects the server version itself, which means it opens a
  connection while the EF services are being built. The database therefore
  has to be reachable when Jellyfin starts.

### 4. Start and verify

```bash
docker compose up -d && docker logs -f jellyfin 2>&1 | grep -iE 'mysql|plugin|migrat'
```

Expected startup sequence:

1. `MySQL connection string: Server=...` (password stripped) — plugin loaded
2. EF Core applies the embedded migrations — schema created
3. Setup wizard on first run (empty database)

Verify from the database side:

```sql
SHOW TABLES IN jellyfin;   -- BaseItems, Users, UserData, __EFMigrationsHistory, ...
```

## Schema notes

SQLite does not enforce declared string lengths, and real Jellyfin data
routinely exceeds them, so the provider maps non-indexed string columns to
`longtext` to keep the database lossless (see `MySqlModelCustomizer`).

InnoDB cannot index a `TEXT`/`BLOB` column without a prefix length, and the
Oracle provider does **not** emit prefix lengths (its migrations generator
ignores the `MySQL:IndexPrefixLength` annotation, and the generator class is
internal so it cannot be extended). The plugin therefore gives every string
column that is part of a key or index a **bounded `varchar`** sized to that
key's share of InnoDB's 3072-byte limit. In practice the cap is
750 characters (3000 bytes) for a single-column key, and less when the key
has other columns.

Unindexed columns — including the large `BaseItems.Data` blob — remain
`longtext` and are unaffected. If a real value ever exceeds the cap on an
indexed column, MySQL rejects the write; shorten it or reindex. Usernames,
device ids, access tokens and paths are all far below the limit in practice.

## Migrating an existing SQLite instance

Jellyfin 12's built-in backup is database-agnostic (JSON per table inside
the archive), which makes it a migration vehicle:

1. On the SQLite instance, Dashboard → Backups → create a backup with the
   Database option enabled. Same Jellyfin version as the target is best;
   an older 12.x source also works (the restore only rejects backups
   from a *newer* server, and the missing code migrations are applied
   automatically afterwards).
2. Remove the SQLite database config from the archive so the restore cannot
   flip the instance back: `zip -d jellyfin-backup-*.zip "Config/database.xml"`
3. Switch the instance to this plugin (steps above), start it — schema is
   created, setup wizard appears; do **not** complete the wizard.
4. Dashboard → Backups → restore the archive. This purges the MySQL tables
   and re-inserts all users, watch states and library data.
5. Restart. The restore replaces `__EFMigrationsHistory` with the source
   instance's rows, which lack this plugin's schema migration — the plugin
   detects this on startup (schema present but its own migrations
   unrecorded) and re-stamps them automatically; look for
   `Re-stamping N plugin migration(s) as applied` in the log.

   With plugin builds that predate the self-heal, the next startup fails
   with `Table 'ActivityLogs' already exists`. Fix it with a single insert
   (use the actual migration id from
   `Jellyfin.Plugin.MySql/Database/Migrations/`):

   ```sql
   INSERT INTO jellyfin.__EFMigrationsHistory (MigrationId, ProductVersion)
   VALUES ('<timestamp>_InitialCreate', '10.0.11');
   ```

   **Do not delete the other rows.** They record Jellyfin's internal code
   migrations; removing them makes the server replay legacy pre-10.9
   migration routines against the restored data — at best crashing on the
   missing SQLite files (`no such table: TypedBaseItems`), at worst
   overwriting the freshly restored library. The leftover rows from the
   source's SQLite schema migrations are inert and can stay.

## Backups

- Jellyfin's built-in backup/restore (Dashboard → Backups) works fully
  against MySQL — no external tools needed.
- The provider additionally makes a safety dump before server schema
  migrations, stored in `<data dir>/MySqlBackups/`. It looks for `mysqldump`
  first and falls back to `mariadb-dump`, so it works with either client tool
  package; if neither is present the dump is skipped with a warning (stock
  Jellyfin images ship neither). Standard `mysqldump` cron jobs against the
  database server are recommended regardless.

## Upgrading Jellyfin

The plugin is version-coupled to the server. For a new Jellyfin release:

1. Bump the `Jellyfin.Controller` / `Jellyfin.Model` package versions in
   `Jellyfin.Plugin.MySql/Jellyfin.Plugin.MySql.csproj`
2. Generate a new migration: `./generate-migration.sh <Name>`
3. Rebuild, redeploy, update `targetAbi` in `build.yaml` / `meta.json`
4. Only then upgrade the Jellyfin server

## Upgrading from 1.x

1.x targeted Jellyfin 10.11 on EF Core 9 via Pomelo. **There is no in-place
upgrade path**: the 2.0 schema is different (indexed string columns are
bounded `varchar` instead of `longtext` + prefix) and MariaDB is no longer
supported. Use the SQLite-backup round trip described above against a fresh
database, or restore into an empty MySQL schema.

The `MYSQL_SERVER_VERSION` environment variable is gone — the provider has no
server-version option to set.

## Provider choice

Why Oracle's provider rather than Pomelo:

- Jellyfin 12 ships EF Core 10. Pomelo's latest release (9.0.0) is built
  against EF Core 9 and has no EF10 build on nuget.org or its nightly feed
  (upstream issue #2007 is still open), so it cannot even restore alongside
  `Jellyfin.Controller` 12.
- Oracle's provider does support EF Core 10, at the cost of MariaDB support
  and the prefix-index limitation described in [Schema notes](#schema-notes).

## Repository layout

| Path | Purpose |
|---|---|
| `Jellyfin.Plugin.MySql/` | Plugin source (provider, design-time factory, migrations) |
| `generate-migration.sh` | Dockerized `dotnet ef migrations add` |
| `Dockerfile` | Optional: Jellyfin image with the plugin baked in |
| `docker/` | Entrypoint + `database.xml` template for that image |
| `build.yaml` | JPRM packaging definition (plugin catalog distribution) |
| `.github/workflows/release.yml` | Tag push → zip + GitHub Release + `manifest.json` on gh-pages |

## License

The plugin source is GPL-3.0, derived from
[Jellyfin.Pgsql](https://github.com/JPVenson/Jellyfin.Pgsql).

It links against `MySql.EntityFrameworkCore` / `MySql.Data`, which Oracle
licenses under **GPL-2.0-only WITH Universal-FOSS-exception-1.0**. That is a
different license from this plugin's GPL-3.0, and GPL-2.0-only is not
compatible with GPL-3.0 in the usual sense. Distributing a combined work
therefore needs care: the Universal FOSS exception is what permits combining
Oracle's libraries with code under other terms, but the combined work's terms
must not restrict the FOSS components themselves. Review before publishing
binaries, and consider the implications for a Jellyfin plugin catalog.
