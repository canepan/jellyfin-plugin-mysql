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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging;
using MySql.Data.MySqlClient;
using MySql.EntityFrameworkCore.Extensions;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Configures jellyfin to use a MySQL database.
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

        // The provider detects the server version itself (there is no version
        // parameter on UseMySQL), so the first connection is opened while the
        // EF services are being built rather than lazily on first query.
        options.UseMySQL(_connectionBuilder.ConnectionString);

        // The plugin owns the migrations for this provider, so they must not be
        // looked up in the Jellyfin assembly (the MySQL provider has no
        // MigrationsAssembly hook of its own).
        MySqlMigrationsAssembly.Use(options, GetType().Assembly);

        // Applies index prefix lengths + UTC DateTime converters after the
        // full entity model is built (see MySqlModelCustomizer).
        options.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCustomizer, MySqlModelCustomizer>();

        // Inlines EF.Parameter-wrapped collections as constants, so EF Core 10
        // falls back to its default IN (@p1, @p2, ...) translation instead of
        // the single JSON array parameter (see
        // MySqlQueryTranslationPreprocessorFactory).
        options.ReplaceService<Microsoft.EntityFrameworkCore.Query.IQueryTranslationPreprocessorFactory, MySqlQueryTranslationPreprocessorFactory>();
    }

    /// <inheritdoc/>
    public void OnModelCreating(ModelBuilder modelBuilder)
    {
        // utf8mb4 for full unicode support. NOPAD binary collation matches
        // SQLite BINARY semantics exactly: case-sensitive AND trailing-space
        // sensitive - plain utf8mb4_bin is PAD SPACE, which would treat 'x' and
        // 'x ' as duplicates in unique indexes, and the SQLite data contains
        // such pairs. MySQL 8.0 also ships utf8mb4_0900_bin, which has the same
        // NO PAD semantics.
        modelBuilder.HasCharSet("utf8mb4");

        // Fully qualified: Microsoft.EntityFrameworkCore also has a UseCollation.
        MySQLModelBuilderExtensions.UseCollation(modelBuilder, "utf8mb4_nopad_bin");

        // NOTE: JellyfinDbContext invokes this hook BEFORE applying the
        // entity configurations, so the model is still empty here. All
        // entity-dependent adjustments (index prefix lengths, DateTime
        // converters) live in MySqlModelCustomizer, which runs when the
        // model is complete.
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
    }

    /// <inheritdoc/>
    public Task RunShutdownTask(CancellationToken cancellationToken)
    {
        return ClearConnectionPoolsAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<string> MigrationBackupFast(CancellationToken cancellationToken)
    {
        // This hook runs before the server applies pending migrations, which
        // makes it the right place to detect and repair a migration history
        // table clobbered by Jellyfin's built-in backup restore.
        await RepairMigrationHistoryAfterRestoreAsync(cancellationToken).ConfigureAwait(false);

        var key = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var backupFolder = Path.Combine(_applicationPaths.DataPath, BackupFolderName);
        Directory.CreateDirectory(backupFolder);

        var connectionBuilder = GetConnectionBuilder();
        var backupFile = Path.Combine(backupFolder, $"{key}_{connectionBuilder.Database}.sql");

        var arguments =
            $"--host={connectionBuilder.Server} --port={connectionBuilder.Port} " +
            $"--user={connectionBuilder.UserID} --single-transaction --routines --triggers " +
            $"--result-file=\"{backupFile}\" {connectionBuilder.Database}";

        var tool = await FindAvailableToolAsync("mysqldump", "mariadb-dump", cancellationToken).ConfigureAwait(false);
        if (tool is null)
        {
            // Stock Jellyfin images do not ship the MySQL client tools.
            // Skip the safety dump rather than blocking server migrations;
            // external databases should have their own backup regimen anyway.
            _logger.LogWarning(
                "Neither mysqldump nor mariadb-dump is available in this environment; skipping the pre-migration database backup. "
                + "Take a manual dump of '{Database}' before upgrading if desired.",
                connectionBuilder.Database);
            return key;
        }

        await RunProcessAsync(tool, arguments, connectionBuilder.Password, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("MySQL backup completed successfully: {BackupFile}", backupFile);
        return key;
    }

    /// <inheritdoc/>
    public async Task RestoreBackupFast(string key, CancellationToken cancellationToken)
    {
        await ClearConnectionPoolsAsync(cancellationToken).ConfigureAwait(false);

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

        var tool = await FindAvailableToolAsync("mysql", "mariadb", cancellationToken).ConfigureAwait(false);
        if (tool is null)
        {
            _logger.LogCritical("Neither the mysql nor the mariadb client is available; cannot restore backup {Key}", key);
            return;
        }

        await RunProcessAsync(tool, arguments, connectionBuilder.Password, cancellationToken).ConfigureAwait(false);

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

                var productVersion = typeof(DbContext).Assembly.GetName().Version?.ToString(3) ?? "10.0.0";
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

    private static async Task ClearConnectionPoolsAsync(CancellationToken cancellationToken)
    {
        // MySql.Data exposes pool clearing as an instance method, so a
        // throwaway connection is used to reach the process-wide pools.
        using var connection = new MySqlConnection();
        await connection.ClearAllPoolsAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> FindAvailableToolAsync(string primary, string fallback, CancellationToken cancellationToken)
    {
        foreach (var tool in new[] { primary, fallback })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsOnPathAsync(tool, cancellationToken).ConfigureAwait(false))
            {
                return tool;
            }
        }

        return null;
    }

    private static async Task<bool> IsOnPathAsync(string fileName, CancellationToken cancellationToken)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPath = Path.Combine(directory.Trim(), fileName + extension);
                if (File.Exists(fullPath))
                {
                    return true;
                }
            }
        }

        return false;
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
        var safeConnectionString = new MySqlConnectionStringBuilder(connectionBuilder.ConnectionString) { Password = string.Empty }.ConnectionString;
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
            DefaultCommandTimeout = uint.Parse(Environment.GetEnvironmentVariable("MYSQL_COMMAND_TIMEOUT") ?? "30", CultureInfo.InvariantCulture)
        };

        // MySql.Data exposes the character set through the connection string
        // dictionary rather than a strongly typed property.
        connectionBuilder["Character Set"] = "utf8mb4";

        var sslMode = Environment.GetEnvironmentVariable("MYSQL_SSLMODE");
        if (!string.IsNullOrEmpty(sslMode))
        {
            connectionBuilder.SslMode = ParseSslMode(sslMode);
        }

        return connectionBuilder;
    }

    private static MySqlSslMode ParseSslMode(string value)
    {
        // MySql.Data has no "None" member (an unencrypted connection is
        // "Disabled"), and MySQL clients traditionally spell it "disable"/"none".
        return Enum.TryParse<MySqlSslMode>(value, ignoreCase: true, out var parsed)
            ? parsed
            : value.ToLowerInvariant() switch
            {
                "none" => MySqlSslMode.Disabled,
                "verify-ca" or "verifyca" => MySqlSslMode.VerifyCA,
                "verify-full" or "verifyfull" => MySqlSslMode.VerifyFull,
                "required" or "require" => MySqlSslMode.Required,
                "disabled" or "disable" => MySqlSslMode.Disabled,
                _ => throw new InvalidOperationException($"Unknown MYSQL_SSLMODE value '{value}'. Use one of: Disabled, Preferred, Required, VerifyCA, VerifyFull.")
            };
    }
}
