using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Keeps the two user-link columns on <see cref="Permission"/> and
/// <see cref="Preference"/> in agreement on every save.
///
/// Jellyfin's <c>User.Permissions</c>/<c>User.Preferences</c> navigations are
/// mapped (in core) to the shadow foreign keys <c>Permission_Permissions_Guid</c>
/// and <c>Preference_Preferences_Guid</c> via <c>[ForeignKey(...)]</c>, so every
/// <c>.Include(u =&gt; u.Permissions)</c> reads through those columns. Under this
/// provider, however, inserts populate the sibling scalar <c>UserId</c> and leave
/// the shadow FK NULL. The result is that nothing the server writes is readable
/// by the server: <c>GetUserById</c> always sees an empty permission set,
/// re-seeds the defaults, and <c>UpdateUserAsync</c>'s clear-and-re-add can never
/// see (and therefore never delete) the old rows - so every user update appends
/// another invisible generation, growing the tables without bound.
///
/// This interceptor copies whichever of the two columns is set into the one that
/// is NULL just before the rows are written, so reads and the
/// <c>IX_Permissions_UserId_Kind</c> unique index both see a populated value.
/// </summary>
internal sealed class UserForeignKeyBackfillInterceptor : SaveChangesInterceptor
{
    private const string PermissionForeignKey = "Permission_Permissions_Guid";
    private const string PreferenceForeignKey = "Preference_Preferences_Guid";

    /// <inheritdoc/>
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Backfill(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    /// <inheritdoc/>
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Backfill(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static void Backfill(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            string foreignKeyName;
            if (entry.Entity is Permission)
            {
                foreignKeyName = PermissionForeignKey;
            }
            else if (entry.Entity is Preference)
            {
                foreignKeyName = PreferenceForeignKey;
            }
            else
            {
                continue;
            }

            // Both columns must exist in the model for this to apply.
            if (entry.Metadata.FindProperty("UserId") is null
                || entry.Metadata.FindProperty(foreignKeyName) is null)
            {
                continue;
            }

            var userIdEntry = entry.Property("UserId");
            var foreignKeyEntry = entry.Property(foreignKeyName);

            var userId = userIdEntry.CurrentValue as Guid?;
            var foreignKey = foreignKeyEntry.CurrentValue as Guid?;

            if (userId.HasValue && !foreignKey.HasValue)
            {
                foreignKeyEntry.CurrentValue = userId.Value;
            }
            else if (foreignKey.HasValue && !userId.HasValue)
            {
                userIdEntry.CurrentValue = foreignKey.Value;
            }
        }
    }
}
