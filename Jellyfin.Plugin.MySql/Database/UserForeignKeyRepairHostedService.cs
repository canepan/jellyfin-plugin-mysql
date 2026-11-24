using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// One-time, idempotent repair for databases written by earlier versions of
/// this plugin (and by SQLite-&gt;MySQL migrations), where the user link on the
/// permission/preference tables ended up in the wrong column.
///
/// Jellyfin reads these rows through the shadow foreign keys
/// <c>Permission_Permissions_Guid</c>/<c>Preference_Preferences_Guid</c>; older
/// writes left those NULL and put the user id in <c>UserId</c> (or nowhere at
/// all). This service runs once at startup and:
/// <list type="number">
/// <item>moves the user id into <c>UserId</c> where only the shadow FK had it;</item>
/// <item>deletes orphan rows that carry no user link at all;</item>
/// <item>collapses duplicates to a single row per <c>(UserId, Kind)</c>, keeping the newest;</item>
/// <item>sets the shadow FK equal to <c>UserId</c> so Jellyfin can read the rows again.</item>
/// </list>
/// After this runs, <see cref="UserForeignKeyBackfillInterceptor"/> keeps the two
/// columns in agreement for all future writes, so the repair never needs to run
/// again (the guard query short-circuits it).
/// </summary>
public sealed class UserForeignKeyRepairHostedService : IHostedService
{
    private const int BatchSize = 20000;

    private static readonly (string Table, string ForeignKey)[] _targets =
    {
        ("Permissions", "Permission_Permissions_Guid"),
        ("Preferences", "Preference_Preferences_Guid"),
    };

    private readonly IDbContextFactory<JellyfinDbContext> _dbContextFactory;
    private readonly ILogger<UserForeignKeyRepairHostedService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserForeignKeyRepairHostedService"/> class.
    /// </summary>
    /// <param name="dbContextFactory">The Jellyfin database context factory.</param>
    /// <param name="logger">A logger.</param>
    public UserForeignKeyRepairHostedService(
        IDbContextFactory<JellyfinDbContext> dbContextFactory,
        ILogger<UserForeignKeyRepairHostedService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RepairAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never block server startup on the repair; if it failed because the
            // schema is not there yet, a later start will pick it up.
            _logger.LogError(ex, "MySQL permission/preference user-link repair failed; continuing startup");
        }
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RepairAsync(CancellationToken cancellationToken)
    {
        var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            if (!await RepairNeededAsync(context, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            _logger.LogWarning(
                "Detected legacy permission/preference rows whose user link is missing the foreign key "
                + "Jellyfin reads through. Repairing (consolidating the user id, removing orphans and duplicates). "
                + "This runs once and may take a moment on a badly bloated table.");

            foreach (var (table, foreignKey) in _targets)
            {
                // 1. Move the user id into the scalar column when only the shadow FK carries it.
                await ExecuteAsync(
                    context,
                    $"UPDATE `{table}` SET `UserId` = `{foreignKey}` WHERE `UserId` IS NULL AND `{foreignKey}` IS NOT NULL",
                    cancellationToken).ConfigureAwait(false);

                // 2. Drop orphans that have no user link at all (re-seed garbage).
                await BatchDeleteAsync(
                    context,
                    $"DELETE FROM `{table}` WHERE `UserId` IS NULL LIMIT {BatchSize}",
                    table,
                    "orphaned",
                    cancellationToken).ConfigureAwait(false);

                // 3. Collapse duplicates to one row per (UserId, Kind), keeping the newest (highest Id).
                await BatchDeleteAsync(
                    context,
                    $"DELETE FROM `{table}` WHERE `Id` NOT IN "
                    + $"(SELECT keep FROM (SELECT MAX(`Id`) AS keep FROM `{table}` GROUP BY `UserId`, `Kind`) t) "
                    + $"LIMIT {BatchSize}",
                    table,
                    "duplicate",
                    cancellationToken).ConfigureAwait(false);

                // 4. Make the shadow FK (what Jellyfin reads through) match the scalar column.
                await ExecuteAsync(
                    context,
                    $"UPDATE `{table}` SET `{foreignKey}` = `UserId` WHERE `{foreignKey}` IS NULL OR `{foreignKey}` <> `UserId`",
                    cancellationToken).ConfigureAwait(false);

                _logger.LogInformation("Repaired user links in `{Table}`.", table);
            }
        }
    }

    private async Task<bool> RepairNeededAsync(JellyfinDbContext context, CancellationToken cancellationToken)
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
        catch (Exception ex)
        {
            // Tables not present yet (fresh install) or database unreachable: nothing to repair.
            _logger.LogDebug(ex, "Permission/preference repair check skipped");
            return false;
        }
    }

    private static async Task ExecuteAsync(JellyfinDbContext context, string sql, CancellationToken cancellationToken)
    {
#pragma warning disable EF1002 // table/column names come from this plugin, not from user input
        await context.Database.ExecuteSqlRawAsync(sql, cancellationToken).ConfigureAwait(false);
#pragma warning restore EF1002
    }

    private async Task BatchDeleteAsync(
        JellyfinDbContext context,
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
            _logger.LogInformation("Removed {Count} {What} row(s) from `{Table}`.", total, what, table);
        }
    }
}
