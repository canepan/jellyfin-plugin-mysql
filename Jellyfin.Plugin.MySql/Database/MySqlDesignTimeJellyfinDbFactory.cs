using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// The design time factory for <see cref="JellyfinDbContext"/>.
/// Only used for creating migrations, never at runtime, so a static
/// server version is used and no database connection is required.
/// </summary>
internal sealed class MySqlDesignTimeJellyfinDbFactory : IDesignTimeDbContextFactory<JellyfinDbContext>
{
    public JellyfinDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<JellyfinDbContext>();
        optionsBuilder.UseMySql(
            new MariaDbServerVersion(new System.Version(11, 4)),
            // Note: keep this the LAST builder call. Query-translation flags
            // (primitive collections etc.) are runtime-only and must not be
            // set here: Pomelo 9.0.0's options cloning loses settings from
            // earlier calls, which breaks 'dotnet ef migrations add' with
            // "target project doesn't match your migrations assembly".
            f => f.MigrationsAssembly(GetType().Assembly));
        optionsBuilder.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCustomizer, MySqlModelCustomizer>();

        return new JellyfinDbContext(
            optionsBuilder.Options,
            NullLogger<JellyfinDbContext>.Instance,
            new MySqlDatabaseProvider(null!, NullLogger<MySqlDatabaseProvider>.Instance),
            new NoLockBehavior(NullLogger<NoLockBehavior>.Instance));
    }
}
