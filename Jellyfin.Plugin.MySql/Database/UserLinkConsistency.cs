using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Keeps the permission/preference user-link columns consistent.
///
/// Jellyfin maps the <c>User.Permissions</c>/<c>User.Preferences</c>
/// navigations (via <c>[ForeignKey]</c>) to the shadow columns
/// <c>Permission_Permissions_Guid</c>/<c>Preference_Preferences_Guid</c> and
/// reads every row through them. Under this provider EF writes the user id into
/// the sibling scalar <c>UserId</c> instead and leaves the shadow FK NULL, so no
/// written row is ever readable: the server sees each user as having no
/// permissions, re-seeds the defaults on every load, and the clear-and-re-add in
/// UpdateUserAsync never sees (so never deletes) the old rows. The tables grow
/// without bound, which is what makes logins, the homepage and search crawl.
///
/// A C# SaveChangesInterceptor cannot fix this (EF owns the shadow FK value and
/// resets it during save), so the fix lives in the database: BEFORE INSERT /
/// BEFORE UPDATE triggers mirror <c>UserId</c> onto the shadow FK, below EF where
/// it cannot be overridden. <see cref="EnsureAsync"/> installs those triggers and
/// repairs any rows already written the wrong way. It is idempotent and guarded,
/// and is invoked from the provider's startup (MigrationBackupFast) and
/// maintenance (RunScheduledOptimisation) hooks rather than from a hosted service
/// (a plugin-registered IHostedService crashes the host with BadImageFormatException
/// on some runtimes).
/// </summary>
internal static class UserLinkConsistency
{
    private const int BatchSize = 20000;

    private static readonly (string Table, string ForeignKey)[] _targets =
    {
        ("Permissions", "Permission_Permissions_Guid"),
        ("Preferences", "Preference_Preferences_Guid"),
    };

    /// <summary>
    /// Installs the sync triggers and repairs legacy rows. Never throws: any
    /// failure is logged so it cannot disrupt startup or the maintenance task.
    /// </summary>
    /// <param name="dbContextFactory">The Jellyfin database context factory, or null if not ready.</param>
    /// <param name="logger">A logger.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task.</returns>
    public static async Task EnsureAsync(
        IDbContextFactory<JellyfinDbContext>? dbContextFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (dbContextFactory is null)
        {
            return;
        }

        try
        {
            var context = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (context.ConfigureAwait(false))
            {
                // Repairs can touch millions of rows on a badly bloated table;
                // the default 30s command timeout is not enough. Every statement
                // below is LIMIT-bounded, so this cannot run away.
                context.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));

                await EnsureTriggersAsync(context, logger, cancellationToken).ConfigureAwait(false);
                await RepairAsync(context, logger, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Tables may not exist yet (fresh install, this hook runs before
            // migrations), or the database may be unreachable. Either way, never
            // disrupt the caller.
            logger.LogDebug(ex, "User-link consistency pass skipped");
        }
    }

    private static async Task EnsureTriggersAsync(JellyfinDbContext context, ILogger logger, CancellationToken cancellationToken)
    {
        foreach (var (table, foreignKey) in _targets)
        {
            foreach (var insert in new[] { true, false })
            {
                var name = $"{table}_fk_sync_{(insert ? "ins" : "upd")}";
                var timing = insert ? "INSERT" : "UPDATE";
                var create =
                    $"CREATE TRIGGER `{name}` BEFORE {timing} ON `{table}` FOR EACH ROW SET "
                    + $"NEW.`{foreignKey}` = COALESCE(NEW.`UserId`, NEW.`{foreignKey}`), "
                    + $"NEW.`UserId` = COALESCE(NEW.`UserId`, NEW.`{foreignKey}`)";

                try
                {
#pragma warning disable EF1002 // identifiers come from this plugin, not from user input
                    await context.Database.ExecuteSqlRawAsync($"DROP TRIGGER IF EXISTS `{name}`", cancellationToken).ConfigureAwait(false);
                    await context.Database.ExecuteSqlRawAsync(create, cancellationToken).ConfigureAwait(false);
#pragma warning restore EF1002
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(
                        ex,
                        "Could not create trigger {Trigger}. If the database user lacks the TRIGGER privilege, "
                        + "grant it (GRANT TRIGGER ON <db>.* TO ...) or permission rows will not be readable and "
                        + "the tables will grow unbounded.",
                        name);
                    return;
                }
            }
        }

        logger.LogInformation("Permission/preference user-link sync triggers are in place.");
    }

    private static async Task RepairAsync(JellyfinDbContext context, ILogger logger, CancellationToken cancellationToken)
    {
        if (!await RepairNeededAsync(context, logger, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        logger.LogWarning(
            "Detected legacy permission/preference rows whose user link is missing the foreign key Jellyfin "
            + "reads through. Repairing (consolidating the user id, removing orphans and duplicates). This runs "
            + "once and may take several minutes on a badly bloated table.");

        foreach (var (table, foreignKey) in _targets)
        {
            // 1. Move the user id into the scalar column when only the shadow FK carries it.
            await BatchAsync(
                context,
                logger,
                $"UPDATE `{table}` SET `UserId` = `{foreignKey}` "
                + $"WHERE `UserId` IS NULL AND `{foreignKey}` IS NOT NULL LIMIT {BatchSize}",
                table,
                "consolidated",
                cancellationToken).ConfigureAwait(false);

            // 2. Drop orphans that have no user link at all (re-seed garbage).
            await BatchAsync(
                context,
                logger,
                $"DELETE FROM `{table}` WHERE `UserId` IS NULL LIMIT {BatchSize}",
                table,
                "orphaned",
                cancellationToken).ConfigureAwait(false);

            // 3. Collapse duplicates to one row per (UserId, Kind), keeping the
            //    oldest (lowest Id). The EXISTS check rides the
            //    IX_Permissions_UserId_Kind index, so each batch stays cheap even
            //    on a huge table (unlike a GROUP BY over the whole table).
            await BatchAsync(
                context,
                logger,
                $"DELETE FROM `{table}` WHERE `Id` IN (SELECT `Id` FROM ("
                + $"SELECT p.`Id` FROM `{table}` p WHERE EXISTS ("
                + $"SELECT 1 FROM `{table}` q "
                + $"WHERE q.`UserId` = p.`UserId` AND q.`Kind` = p.`Kind` AND q.`Id` < p.`Id`) "
                + $"LIMIT {BatchSize}) t)",
                table,
                "duplicate",
                cancellationToken).ConfigureAwait(false);

            // 4. Make the shadow FK (what Jellyfin reads through) match the scalar column.
            await BatchAsync(
                context,
                logger,
                $"UPDATE `{table}` SET `{foreignKey}` = `UserId` "
                + $"WHERE `UserId` IS NOT NULL AND (`{foreignKey}` IS NULL OR `{foreignKey}` <> `UserId`) "
                + $"LIMIT {BatchSize}",
                table,
                "relinked",
                cancellationToken).ConfigureAwait(false);

            logger.LogInformation("Repaired user links in `{Table}`.", table);
        }
    }

    private static async Task<bool> RepairNeededAsync(JellyfinDbContext context, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var flags = await context.Database
                .SqlQueryRaw<int>(
                    "SELECT CASE WHEN EXISTS(SELECT 1 FROM `Permissions` WHERE `Permission_Permissions_Guid` IS NULL) "
                    + "OR EXISTS(SELECT 1 FROM `Preferences` WHERE `Preference_Preferences_Guid` IS NULL) "
                    + "THEN 1 ELSE 0 END AS `Value`")
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return flags.Count > 0 && flags[0] == 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Permission/preference repair check skipped");
            return false;
        }
    }

    private static async Task BatchAsync(
        JellyfinDbContext context,
        ILogger logger,
        string sql,
        string table,
        string what,
        CancellationToken cancellationToken)
    {
        long total = 0;
        int affected;
        do
        {
#pragma warning disable EF1002 // table/column names come from this plugin, not from user input
            affected = await context.Database.ExecuteSqlRawAsync(sql, cancellationToken).ConfigureAwait(false);
#pragma warning restore EF1002
            total += affected;
        }
        while (affected > 0 && !cancellationToken.IsCancellationRequested);

        if (total > 0)
        {
            logger.LogInformation("{What} {Count} row(s) in `{Table}`.", what, total, table);
        }
    }
}
