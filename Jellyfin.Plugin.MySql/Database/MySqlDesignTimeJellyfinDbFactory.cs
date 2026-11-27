using System;
using System.Globalization;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using MySql.Data.MySqlClient;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// The design time factory for <see cref="JellyfinDbContext"/>.
/// Only used for creating migrations, never at runtime.
/// </summary>
/// <remarks>
/// Unlike the Pomelo provider, the Oracle provider has no server-version
/// overload, so a connection string must be supplied. The values below are
/// only used to configure the provider while EF builds the model; point them
/// at a real server (via the MYSQL_* variables) if the tooling needs to
/// connect.
/// </remarks>
internal sealed class MySqlDesignTimeJellyfinDbFactory : IDesignTimeDbContextFactory<JellyfinDbContext>
{
    public JellyfinDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<JellyfinDbContext>();
        optionsBuilder.UseMySQL(GetConnectionString());
        MySqlMigrationsAssembly.Use(optionsBuilder, GetType().Assembly);
        optionsBuilder.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCustomizer, MySqlModelCustomizer>();

        return new JellyfinDbContext(
            optionsBuilder.Options,
            NullLogger<JellyfinDbContext>.Instance,
            new MySqlDatabaseProvider(null!, NullLogger<MySqlDatabaseProvider>.Instance),
            new NoLockBehavior(NullLogger<NoLockBehavior>.Instance));
    }

    private static string GetConnectionString()
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = Environment.GetEnvironmentVariable("MYSQL_HOST") ?? "localhost",
            Port = uint.Parse(Environment.GetEnvironmentVariable("MYSQL_PORT") ?? "3306", CultureInfo.InvariantCulture),
            Database = Environment.GetEnvironmentVariable("MYSQL_DB") ?? "jellyfin",
            UserID = Environment.GetEnvironmentVariable("MYSQL_USER") ?? "jellyfin",
            Password = Environment.GetEnvironmentVariable("MYSQL_PASSWORD") ?? "jellyfin"
        };

        return builder.ConnectionString;
    }
}
