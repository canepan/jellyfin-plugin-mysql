using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Repairs the permission/preference user-link columns.
///
/// Jellyfin reads a user's permissions/preferences through the <c>UserId</c>
/// column; rows with a NULL <c>UserId</c> are invisible to the server, which then
/// treats the user as having no permissions. Earlier plugin builds (and the
/// SQLite-&gt;MySQL migration) could leave the user id only in the sibling shadow
/// column (<c>Permission_Permissions_Guid</c>/<c>Preference_Preferences_Guid</c>),
/// or duplicate rows, which breaks permissions and bloats the tables.
///
/// This pass is conservative and non-destructive to access: it makes sure both
/// columns carry the user id and collapses duplicates to one row per
/// <c>(UserId, Kind)</c>. It never nulls <c>UserId</c> and never creates triggers
/// (an earlier trigger-based approach caused either duplicate-key errors on
/// UpdateUserAsync's clear-and-re-add or, when it nulled <c>UserId</c>, a total
/// loss of permissions). Invoked from the provider's startup
/// (MigrationBackupFast) and maintenance (RunScheduledOptimisation) hooks.
///
/// NOTE: this does not stop fresh re-bloat if the server keeps writing rows with
/// a NULL <c>UserId</c>; the durable fix is to map the User-&gt;Permission
/// relationship onto <c>UserId</c> in the EF model so EF reads and writes the
/// same column. That change must be validated against a throwaway database first.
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
    /// Repairs legacy rows. Never throws: any failure is logged so it cannot
    /// disrupt startup or the maintenance task.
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
                // Repairs can touch many rows on a bloated table; the default 30s
                // command timeout is not enough. Every statement is LIMIT-bounded,
                // so this cannot run away.
                context.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
                await RepairAsync(context, logger, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Tables may not exist yet (fresh install, this hook runs before
            // migrations), or the database may be unreachable. Never disrupt the caller.
            logger.LogDebug(ex, "User-link consistency pass skipped");
        }
    }

    private static async Task RepairAsync(JellyfinDbContext context, ILogger logger, CancellationToken cancellationToken)
    {
        if (!await RepairNeededAsync(context, logger, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        logger.LogWarning(
            "Detected permission/preference rows with an inconsistent user link. Repairing "
            + "(ensuring UserId is populated, removing orphans and duplicates). This runs once and may take "
            + "several minutes on a badly bloated table.");

        foreach (var (table, foreignKey) in _targets)
        {
            // 1. Ensure UserId (the column Jellyfin reads through) is populated
            //    from the shadow column when it is the only one set.
            await BatchAsync(
                context,
                logger,
                $"UPDATE `{table}` SET `UserId` = `{foreignKey}` "
                + $"WHERE `UserId` IS NULL AND `{foreignKey}` IS NOT NULL LIMIT {BatchSize}",
                table,
                "recovered UserId on",
                cancellationToken).ConfigureAwait(false);

            // 2. Drop orphans with no user link at all.
            await BatchAsync(
                context,
                logger,
                $"DELETE FROM `{table}` WHERE `UserId` IS NULL AND `{foreignKey}` IS NULL LIMIT {BatchSize}",
                table,
                "orphaned",
                cancellationToken).ConfigureAwait(false);

            // 3. Collapse duplicates to one row per (UserId, Kind), keeping the
            //    oldest (lowest Id). Rides the IX_Permissions_UserId_Kind index.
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

            // 4. Keep the shadow column in step with UserId (harmless, matches a
            //    healthy row). Never the reverse: UserId must stay populated.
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
                    "SELECT CASE WHEN "
                    + "EXISTS(SELECT 1 FROM `Permissions` WHERE `UserId` IS NULL) "
                    + "OR EXISTS(SELECT 1 FROM `Preferences` WHERE `UserId` IS NULL) "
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
