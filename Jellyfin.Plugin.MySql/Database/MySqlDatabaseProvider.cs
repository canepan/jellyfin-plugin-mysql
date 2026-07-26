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
        });
    }

    /// <inheritdoc/>
    public void OnModelCreating(ModelBuilder modelBuilder)
    {
        // utf8mb4 for full unicode support; *_bin collation matches the
        // case-sensitive comparison semantics of SQLite BINARY (the Pgsql
        // provider does the same with the "C" collation).
        modelBuilder.HasCharSet("utf8mb4");
        modelBuilder.UseCollation("utf8mb4_bin");

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                // Store all DateTime values as UTC, matching the SQLite provider.
                if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                {
                    property.SetValueConverter(
                        new ValueConverter<DateTime, DateTime>(
                            v => v.ToUniversalTime(),
                            v => DateTime.SpecifyKind(v, DateTimeKind.Utc)));
                }
            }

            // InnoDB caps index keys at 3072 bytes and cannot index longtext.
            // With utf8mb4 (4 bytes/char) even a few varchar(255) columns in a
            // composite index blow the limit, so budget the whole key: string
            // columns get index prefixes sized to keep the total under the cap.
            foreach (var index in entityType.GetIndexes())
            {
                const int MaxIndexBytes = 3000; // headroom below InnoDB's 3072
                const int BytesPerChar = 4;     // utf8mb4

                var properties = index.Properties;
                var stringPositions = new List<int>();
                var nonStringBytes = 0;
                for (var i = 0; i < properties.Count; i++)
                {
                    var clrType = Nullable.GetUnderlyingType(properties[i].ClrType) ?? properties[i].ClrType;
                    if (clrType == typeof(string))
                    {
                        stringPositions.Add(i);
                    }
                    else if (clrType == typeof(Guid))
                    {
                        nonStringBytes += 16;
                    }
                    else
                    {
                        nonStringBytes += 8; // int/long/bool/DateTime/enum: safe upper bound
                    }
                }

                if (stringPositions.Count == 0)
                {
                    continue;
                }

                var budgetCharsPerString = Math.Max(32, (MaxIndexBytes - nonStringBytes) / BytesPerChar / stringPositions.Count);
                var prefixLengths = new int[properties.Count];
                var needsPrefix = false;
                foreach (var i in stringPositions)
                {
                    var maxLength = properties[i].GetMaxLength();
                    if (maxLength is null || maxLength > budgetCharsPerString)
                    {
                        prefixLengths[i] = budgetCharsPerString;
                        needsPrefix = true;
                    }
                }

                if (needsPrefix)
                {
                    if (index.IsUnique)
                    {
                        _logger.LogWarning(
                            "Unique index on {Entity} ({Properties}) uses a {Chars}-char prefix; uniqueness is enforced on the prefix only",
                            entityType.DisplayName(),
                            string.Join(", ", properties.Select(p => p.Name)),
                            budgetCharsPerString);
                    }

                    index.SetPrefixLength(prefixLengths);
                }
            }
        }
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
        return MySqlConnection.ClearAllPoolsAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<string> MigrationBackupFast(CancellationToken cancellationToken)
    {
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
