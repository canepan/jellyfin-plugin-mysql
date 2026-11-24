using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.DbConfiguration;
using MediaBrowser.Common.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Pomelo.EntityFrameworkCore.MySql.Infrastructure;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Configures jellyfin to use a MySQL/MariaDB database.
/// </summary>
[JellyfinDatabaseProviderKey("Jellyfin-MySql")]
public sealed class MySqlDatabaseProvider : IJellyfinDatabaseProvider
{
    private const string BackupFolderName = "MySqlBackups";

    private readonly ILogger<MySqlDatabaseProvider> _logger;
    private readonly IApplicationPaths _applicationPaths;
    private MySqlConnectionStringBuilder? _connectionBuilder;

    /// <summary>
    /// Initializes a new instance of the <see cref="MySqlDatabaseProvider"/> class.
    /// </summary>
    /// <param name="applicationPaths">Service to construct the backup paths.</param>
    /// <param name="logger">A logger.</param>
    public MySqlDatabaseProvider(IApplicationPaths applicationPaths, ILogger<MySqlDatabaseProvider> logger)
    {
        _applicationPaths = applicationPaths;
        _logger = logger;
    }

    /// <inheritdoc/>
    public IDbContextFactory<JellyfinDbContext>? DbContextFactory { get; set; }

    /// <inheritdoc/>
    public void Initialise(DbContextOptionsBuilder options, DatabaseConfigurationOptions databaseConfiguration)
    {
        // Prefer the ConnectionString from database.xml; fall back to MYSQL_* env vars.
        var configuredConnectionString = databaseConfiguration.CustomProviderOptions?.ConnectionString;
        _connectionBuilder = !string.IsNullOrWhiteSpace(configuredConnectionString)
            ? new MySqlConnectionStringBuilder(configuredConnectionString)
            : GetConnectionBuilderFromEnvironment();

        LogSafeConnectionString(_connectionBuilder);

        var connectionString = _connectionBuilder.ToString();
        var serverVersion = GetServerVersion(connectionString);

        options.UseMySql(connectionString, serverVersion, mySqlOptions =>
        {
            mySqlOptions.MigrationsAssembly(GetType().Assembly.FullName);
            // Queries like /Items/Resume pass primitive collections (arrays
            // of item types/ids). Pomelo requires the opt-in for such
            // expressions; additionally inline parameterized collections as
            // IN (...) constants so the JSON_TABLE parameter path (broken on
            // MariaDB) is avoided.
            // Order matters: each option call clones Pomelo's options
            // extension, and in 9.0.0 the clone loses the primitive
            // collections flag - so it must be set LAST.
            mySqlOptions.TranslateParameterizedCollectionsToConstants();
            mySqlOptions.EnablePrimitiveCollectionsSupport();
        });

        // Applies index prefix lengths + UTC DateTime converters after the
        // full entity model is built (see MySqlModelCustomizer).
        options.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCustomizer, MySqlModelCustomizer>();

        // Inlines EF.Parameter-wrapped collections as constants; Pomelo's
        // parameter collection translation is broken (see
        // MySqlQueryTranslationPreprocessorFactory).
        options.ReplaceService<Microsoft.EntityFrameworkCore.Query.IQueryTranslationPreprocessorFactory, MySqlQueryTranslationPreprocessorFactory>();
    }

    /// <inheritdoc/>
    public void OnModelCreating(ModelBuilder modelBuilder)
    {
        // utf8mb4 for full unicode support. NOPAD binary collation matches
        // SQLite BINARY semantics exactly: case-sensitive AND trailing-space
        // sensitive. Plain utf8mb4_bin is PAD SPACE in MariaDB, which treats
        // 'x' and 'x ' as duplicates in unique indexes - SQLite data contains
        // such pairs. (MySQL 8 equivalent would be utf8mb4_0900_bin.)
        modelBuilder.HasCharSet("utf8mb4");
        modelBuilder.UseCollation("utf8mb4_nopad_bin");

        // NOTE: JellyfinDbContext invokes this hook BEFORE applying the
        // entity configurations, so the model is still empty here. All
        // entity-dependent adjustments (index prefix lengths, DateTime
        // converters) live in MySqlModelFinalizingConvention, which runs
        // when the model is complete (registered in ConfigureConventions).
    }

    /// <inheritdoc/>
    public void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
    }

    /// <inheritdoc/>
    public async Task RunScheduledOptimisation(CancellationToken cancellationToken)
    {
        if (DbContextFactory is null)
        {
            return;
        }

        var context = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            // InnoDB largely self-maintains; ANALYZE TABLE refreshes optimizer
            // statistics without taking long locks (unlike OPTIMIZE TABLE).
            var tables = context.Model.GetEntityTypes()
                .Select(e => e.GetTableName())
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct()
                .ToList();

            foreach (var table in tables)
            {
                cancellationToken.ThrowIfCancellationRequested();
#pragma warning disable EF1002 // table names come from the EF model, not user input
                await context.Database.ExecuteSqlRawAsync($"ANALYZE TABLE `{table}`", cancellationToken).ConfigureAwait(false);
#pragma warning restore EF1002
            }

            _logger.LogInformation("MySQL database statistics refreshed successfully");
        }

        // Install/refresh the user-link sync triggers and repair any legacy
        // permission/preference rows. Idempotent; a no-op once healthy.
        await UserLinkConsistency.EnsureAsync(DbContextFactory, _logger, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task RunShutdownTask(CancellationToken cancellationToken)
    {
        return MySqlConnection.ClearAllPoolsAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<string> MigrationBackupFast(CancellationToken cancellationToken)
    {
        // This hook runs before the server applies pending migrations, which
        // makes it the right place to detect and repair a migration history
        // table clobbered by Jellyfin's built-in backup restore.
        await RepairMigrationHistoryAfterRestoreAsync(cancellationToken).ConfigureAwait(false);

        // On an upgrade the schema already exists, so this is also a good point
        // to install the user-link sync triggers and repair legacy rows.
        // Idempotent and guarded; harmless (and a no-op) before the schema exists.
        await UserLinkConsistency.EnsureAsync(DbContextFactory, _logger, cancellationToken).ConfigureAwait(false);

        var key = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var backupFolder = Path.Combine(_applicationPaths.DataPath, BackupFolderName);
        Directory.CreateDirectory(backupFolder);

        var connectionBuilder = GetConnectionBuilder();
        var backupFile = Path.Combine(backupFolder, $"{key}_{connectionBuilder.Database}.sql");

        var arguments =
            $"--host={connectionBuilder.Server} --port={connectionBuilder.Port} " +
            $"--user={connectionBuilder.UserID} --single-transaction --routines --triggers " +
            $"--result-file=\"{backupFile}\" {connectionBuilder.Database}";

        try
        {
            await RunProcessAsync("mariadb-dump", arguments, connectionBuilder.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Stock Jellyfin images do not ship the mariadb client tools.
            // Skip the safety dump rather than blocking server migrations;
            // external databases should have their own backup regimen anyway.
            _logger.LogWarning(
                "mariadb-dump is not available in this environment; skipping the pre-migration database backup. "
                + "Take a manual dump of '{Database}' before upgrading if desired.",
                connectionBuilder.Database);
            return key;
        }

        _logger.LogInformation("MySQL backup completed successfully: {BackupFile}", backupFile);
        return key;
    }

    /// <inheritdoc/>
    public async Task RestoreBackupFast(string key, CancellationToken cancellationToken)
    {
        await MySqlConnection.ClearAllPoolsAsync(cancellationToken).ConfigureAwait(false);

        var connectionBuilder = GetConnectionBuilder();
        var backupFile = Path.Combine(_applicationPaths.DataPath, BackupFolderName, $"{key}_{connectionBuilder.Database}.sql");

        if (!File.Exists(backupFile))
        {
            _logger.LogCritical("Tried to restore a backup that does not exist: {Key}", key);
            return;
        }

        var arguments =
            $"--host={connectionBuilder.Server} --port={connectionBuilder.Port} " +
            $"--user={connectionBuilder.UserID} --database={connectionBuilder.Database} " +
            $"--execute=\"source {backupFile}\"";

        await RunProcessAsync("mariadb", arguments, connectionBuilder.Password, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("MySQL restore completed successfully from: {BackupFile}", backupFile);
    }

    /// <inheritdoc/>
    public Task DeleteBackup(string key)
    {
        var connectionBuilder = GetConnectionBuilder();
        var backupFile = Path.Combine(_applicationPaths.DataPath, BackupFolderName, $"{key}_{connectionBuilder.Database}.sql");

        if (!File.Exists(backupFile))
        {
            _logger.LogCritical("Tried to delete a backup that does not exist: {Key}", key);
            return Task.CompletedTask;
        }

        File.Delete(backupFile);
        _logger.LogInformation("Deleted backup file: {BackupFile}", backupFile);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task PurgeDatabase(JellyfinDbContext dbContext, IEnumerable<string>? tableNames)
    {
        ArgumentNullException.ThrowIfNull(tableNames);

        var statements = new List<string> { "SET FOREIGN_KEY_CHECKS = 0;" };
        statements.AddRange(tableNames.Select(t => $"TRUNCATE TABLE `{t}`;"));
        statements.Add("SET FOREIGN_KEY_CHECKS = 1;");

#pragma warning disable EF1002 // table names come from the EF model, not user input
        await dbContext.Database.ExecuteSqlRawAsync(string.Join('\n', statements)).ConfigureAwait(false);
#pragma warning restore EF1002
        _logger.LogInformation("MySQL database tables purged successfully");
    }

    /// <summary>
    /// Repairs <c>__EFMigrationsHistory</c> after a Jellyfin built-in backup restore.
    /// The restore replaces the history table with the rows from the backup's source
    /// instance. When that source ran on another provider (typically SQLite), the
    /// plugin's own schema migrations vanish from the history while the schema itself
    /// survives, so the next startup replays InitialCreate and fails with
    /// "table already exists". The code-migration rows restored from the source are
    /// valid and must be preserved (deleting them makes Jellyfin replay legacy
    /// pre-10.9 routines against the restored data).
    /// Detection: ALL plugin migrations pending (none recorded) while the schema
    /// tables already exist. Genuine upgrades never match (earlier migrations are
    /// recorded), and fresh databases never match (no tables yet).
    /// </summary>
    private async Task RepairMigrationHistoryAfterRestoreAsync(CancellationToken cancellationToken)
    {
        if (DbContextFactory is null)
        {
            return;
        }

        try
        {
            var context = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (context.ConfigureAwait(false))
            {
                var allMigrations = context.Database.GetMigrations().ToList();
                var pending = (await context.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false))
                    .ToHashSet(StringComparer.Ordinal);
                if (allMigrations.Count == 0 || pending.Count != allMigrations.Count || !allMigrations.All(pending.Contains))
                {
                    // Fresh install in progress, normal upgrade, or up to date.
                    return;
                }

                var schemaTables = await context.Database
                    .SqlQueryRaw<string>(
                        "SELECT table_name AS `Value` FROM information_schema.tables "
                        + "WHERE table_schema = DATABASE() AND table_name IN ('BaseItems', 'Users')")
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (schemaTables.Count < 2)
                {
                    // Genuinely empty database: let EF create the schema normally.
                    return;
                }

                _logger.LogWarning(
                    "The migration history has no record of this plugin's schema migrations but the schema already exists "
                    + "(typical after restoring a Jellyfin backup taken on another database provider). "
                    + "Re-stamping {Count} plugin migration(s) as applied.",
                    allMigrations.Count);

                var productVersion = typeof(DbContext).Assembly.GetName().Version?.ToString(3) ?? "9.0.0";
                foreach (var migrationId in allMigrations)
                {
                    await context.Database.ExecuteSqlAsync(
                        $"INSERT IGNORE INTO `__EFMigrationsHistory` (`MigrationId`, `ProductVersion`) VALUES ({migrationId}, {productVersion})",
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never block the startup path on this check; if it failed because the
            // database is unreachable, the migration itself will surface the error.
            _logger.LogError(ex, "Could not verify/repair the migration history table");
        }
    }

    private static ServerVersion GetServerVersion(string connectionString)
    {
        // MYSQL_SERVER_VERSION avoids a connection at startup/design time,
        // e.g. "11.4.0-mariadb" or "8.0.36-mysql".
        var configured = Environment.GetEnvironmentVariable("MYSQL_SERVER_VERSION");
        return string.IsNullOrEmpty(configured)
            ? ServerVersion.AutoDetect(connectionString)
            : ServerVersion.Parse(configured);
    }

    private async Task RunProcessAsync(string fileName, string arguments, string? password, CancellationToken cancellationToken)
    {
        var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                // MYSQL_PWD keeps the password off the command line
                Environment = { ["MYSQL_PWD"] = password },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        _logger.LogInformation("Running {FileName}", fileName);
        process.Start();

        // Read both pipes while the tool runs; an unread redirected pipe
        // deadlocks once it fills (see JPVenson/Jellyfin.Pgsql#39).
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        var error = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            _logger.LogError("{FileName} failed with exit code {ExitCode}: {Error}", fileName, process.ExitCode, error);
            throw new InvalidOperationException($"{fileName} failed: {error}");
        }
    }

    private MySqlConnectionStringBuilder GetConnectionBuilder()
    {
        // Set by Initialise (from database.xml or environment); backup/restore
        // paths can run before/without it, then fall back to the environment.
        return _connectionBuilder ?? GetConnectionBuilderFromEnvironment();
    }

    private void LogSafeConnectionString(MySqlConnectionStringBuilder connectionBuilder)
    {
        var safeConnectionString = new MySqlConnectionStringBuilder(connectionBuilder.ToString()) { Password = string.Empty }.ToString();
        _logger.LogInformation("MySQL connection string: {ConnectionString}", safeConnectionString);
    }

    private MySqlConnectionStringBuilder GetConnectionBuilderFromEnvironment()
    {
        var connectionBuilder = new MySqlConnectionStringBuilder
        {
            Server = Environment.GetEnvironmentVariable("MYSQL_HOST") ?? "localhost",
            Port = uint.Parse(Environment.GetEnvironmentVariable("MYSQL_PORT") ?? "3306", CultureInfo.InvariantCulture),
            Database = Environment.GetEnvironmentVariable("MYSQL_DB") ?? "jellyfin",
            UserID = Environment.GetEnvironmentVariable("MYSQL_USER") ?? "jellyfin",
            Password = Environment.GetEnvironmentVariable("MYSQL_PASSWORD")
                ?? throw new InvalidOperationException("MySQL connection not configured: set the ConnectionString in database.xml or the MYSQL_PASSWORD environment variable"),
            CharacterSet = "utf8mb4",
            DefaultCommandTimeout = uint.Parse(Environment.GetEnvironmentVariable("MYSQL_COMMAND_TIMEOUT") ?? "30", CultureInfo.InvariantCulture)
        };

        var sslMode = Environment.GetEnvironmentVariable("MYSQL_SSLMODE");
        if (!string.IsNullOrEmpty(sslMode))
        {
            connectionBuilder.SslMode = Enum.Parse<MySqlSslMode>(sslMode, ignoreCase: true);
        }

        return connectionBuilder;
    }
}
