# Jellyfin MySQL Database Provider

Experimental database provider plugin that lets **stock Jellyfin 10.11**
use a **MySQL/MariaDB** server instead of the default SQLite database.

Modeled on [JPVenson/Jellyfin.Pgsql](https://github.com/JPVenson/Jellyfin.Pgsql)
(the reference implementation for Jellyfin's experimental external-database
support), using the [Pomelo](https://github.com/PomeloFoundation/Pomelo.EntityFrameworkCore.MySql)
EF Core provider.

> **Status: experimental.** Built and tested against Jellyfin **10.11.11**.
> The plugin embeds EF Core migrations generated for that exact server
> version — do not use it with other versions without rebuilding.

## Requirements

- Docker (all build steps run in containers; no .NET SDK needed on the host)
- A MySQL 8.x / MariaDB 10.6+ server (Galera clusters work; point the
  connection at a single node or a VIP)
- Jellyfin 10.11.11 (pin the image tag; do not use the floating `:10.11`)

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
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:9.0 \
  dotnet publish Jellyfin.Plugin.MySql/Jellyfin.Plugin.MySql.csproj -c Release -o /src/dist
sudo chown -R "$USER": dist
```

`dist/` now contains `Jellyfin.Plugin.MySql.dll` plus its dependencies
(`Pomelo.EntityFrameworkCore.MySql.dll`, `MySqlConnector.dll`, ...).

Alternative: `docker build -t jellyfin-mysql:10.11 .` produces a ready-to-run
image based on `jellyfin/jellyfin:10.11` with the plugin pre-installed and an
entrypoint that re-installs it on every start (see `docker/entrypoint.sh`).

## Deploy (stock Jellyfin image)

### 1. Prepare the database

```sql
CREATE DATABASE jellyfin CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
CREATE USER 'jellyfin'@'%' IDENTIFIED BY 'your_password';
GRANT ALL PRIVILEGES ON jellyfin.* TO 'jellyfin'@'%';
```

(Restrict the user host pattern to your Jellyfin host/subnet where possible.
If Jellyfin connects through a docker bridge published port on the same
host, the connection arrives NAT-ed as the bridge gateway IP.)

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
- Optional: `MYSQL_SERVER_VERSION` (e.g. `11.4.0-mariadb`, `8.0.36-mysql`)
  skips the version-detection connection at startup.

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

## Migrating an existing SQLite instance

Jellyfin 10.11's built-in backup is database-agnostic (JSON per table inside
the archive), which makes it a migration vehicle:

1. On the SQLite instance, Dashboard → Backups → create a backup with the
   Database option enabled. Same Jellyfin version as the target is best;
   an older 10.11.x source also works (the restore only rejects backups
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
   VALUES ('<timestamp>_InitialCreate', '9.0.11');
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
- The provider additionally makes a safety dump via `mariadb-dump` before
  server schema migrations (stored in `<data dir>/MySqlBackups/`). This
  requires the mariadb client tools in the container — present in the
  bundled `Dockerfile` image, absent in stock images. Standard `mariadb-dump`
  cron jobs against the database server are recommended regardless.

## Upgrading Jellyfin

The plugin is version-coupled to the server. For a new Jellyfin release:

1. Bump the `Jellyfin.Controller` / `Jellyfin.Model` package versions in
   `Jellyfin.Plugin.MySql/Jellyfin.Plugin.MySql.csproj`
2. Generate a new migration: `./generate-migration.sh <Name>`
3. Rebuild, redeploy, update `targetAbi` in `build.yaml` / `meta.json`
4. Only then upgrade the Jellyfin server

## Troubleshooting

### Runaway `Permissions` / `Preferences` tables (slow homepage, empty searches, hanging logins)

Builds before **1.0.2** could grow the `Permissions` and `Preferences` tables
without bound — hundreds of thousands of rows for a handful of users — which
makes every login and homepage load scan huge tables (symptoms: slow or
crashing clients, searches returning nothing, logins that hang).

Cause: Jellyfin reads a user's permissions/preferences through the `UserId`
column. Under this provider, writes could leave `UserId` NULL (the user id ended
up only in the sibling shadow column `Permission_Permissions_Guid` /
`Preference_Preferences_Guid`, e.g. after the SQLite->MySQL migration), so the
server saw each user as having no permissions, re-seeded the defaults on every
load, and never cleaned up the old invisible rows. The tables grew without
bound, and scanning them is what makes logins, the homepage and search crawl.

**Status:** a non-destructive repair ships in the provider and runs from its
startup (`MigrationBackupFast`) and maintenance (`RunScheduledOptimisation`)
hooks: it ensures `UserId` is populated, drops orphans, and collapses duplicates
to one row per `(UserId, Kind)`. Run Dashboard -> Scheduled Tasks -> **Optimize
database** to apply it, and look for `Repaired user links in ...` in the log.

The underlying cause is in Jellyfin **core**, not this plugin: `UpdateUserAsync`
replaces a user's permissions with `Permissions.Clear()` followed by re-adds,
and because the `UserId` foreign key is optional, EF *nulls* `UserId` on the old
rows (orphaning them) instead of deleting them. Core then reads by `UserId`, so
the orphans are invisible and accumulate. A database *provider plugin* cannot
safely change that relationship's delete behaviour: forcing it `required` +
`Cascade` is reset by EF's conventions (or destabilises the host), and
column-mirroring triggers either collide with the `IX_Permissions_UserId_Kind`
unique index during the clear-and-re-add or, if they null `UserId`, wipe every
user's permissions. So the plugin's role is to **sweep the orphans**, and the
practical fix is to run that sweep often. The real fix belongs upstream in how
core replaces permissions (it would help the PostgreSQL provider too).

**Keep the sweep frequent.** Set the **Optimize database** scheduled task to a
short interval (e.g. every few hours) so orphaned rows are cleared before they
pile up. If you prefer a cleanup that is independent of Jellyfin's scheduler
(useful when several Jellyfin instances share the database), schedule it in
MariaDB itself with an EVENT:

```sql
SET GLOBAL event_scheduler = ON;            -- and `event_scheduler = ON` in my.cnf on each node
CREATE EVENT IF NOT EXISTS jellyfin_sweep_orphans
  ON SCHEDULE EVERY 1 HOUR
  DO BEGIN
    DELETE FROM jellyfin.Permissions WHERE UserId IS NULL;
    DELETE FROM jellyfin.Preferences WHERE UserId IS NULL;
  END;
```

Replace `jellyfin` with your database name, and grant the `EVENT` privilege to
whoever creates it. On a Galera cluster the event runs on whichever node has the
scheduler enabled, and the deletes replicate normally; enabling it on every node
is harmless (the `WHERE UserId IS NULL` deletes are idempotent). Removing it is
`DROP EVENT jellyfin_sweep_orphans;`.

To clean the tables by hand (stop Jellyfin first, back up the two tables). The
fast way on a badly bloated table is a drop-and-swap, which removes the bulk as
a DDL drop instead of row-by-row, keeping `UserId` populated:

```sql
SET SESSION foreign_key_checks = 0;
UPDATE Permissions SET UserId = Permission_Permissions_Guid
  WHERE UserId IS NULL AND Permission_Permissions_Guid IS NOT NULL;
CREATE TABLE Permissions_new LIKE Permissions;
INSERT INTO Permissions_new
  SELECT * FROM Permissions WHERE Id IN (SELECT keep FROM
    (SELECT MIN(Id) AS keep FROM Permissions WHERE UserId IS NOT NULL GROUP BY UserId, Kind) t);
UPDATE Permissions_new SET Permission_Permissions_Guid = UserId;
RENAME TABLE Permissions TO Permissions_bak, Permissions_new TO Permissions;
-- repeat the five statements for Preferences (Preference_Preferences_Guid)
SET SESSION foreign_key_checks = 1;
-- drop the _bak tables once the counts look right
```

Do **not** null `UserId` and do **not** add column-mirroring triggers — Jellyfin
reads through `UserId`, so a NULL there makes every user appear to have no
permissions (only "Playlists" visible, no dashboard).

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

GPL-3.0, derived from [Jellyfin.Pgsql](https://github.com/JPVenson/Jellyfin.Pgsql).
