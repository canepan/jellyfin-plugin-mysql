using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Replaces EF Core's model customizer to apply MySQL specific adjustments
/// AFTER the full Jellyfin entity model has been built.
/// (JellyfinDbContext calls the provider's OnModelCreating hook before the
/// entity configurations are applied, so the model is empty at that point.)
/// Registered via options.ReplaceService in both the runtime provider and
/// the design-time factory.
/// </summary>
internal sealed class MySqlModelCustomizer : ModelCustomizer
{
    private const int MaxKeyBytes = 3000; // headroom below InnoDB's 3072 limit
    private const int BytesPerChar = 4;   // utf8mb4
    private const int GuidChars = 36;     // Guids map to char(36)
    private const int NonStringColumnBytes = 8; // int/long/bool/DateTime/enum: safe upper bound
    private const int MinBudgetChars = 32;

    public MySqlModelCustomizer(ModelCustomizerDependencies dependencies)
        : base(dependencies)
    {
    }

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        // Runs JellyfinDbContext.OnModelCreating + entity configurations first.
        base.Customize(modelBuilder, context);

        var entityCount = 0;
        var boundedStringCount = 0;

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            entityCount++;

            // Keys and indexes are capped before the columns are typed: an
            // indexed string column has to be a bounded varchar, because
            // InnoDB cannot index a TEXT/BLOB column at all (prefix indexes are
            // not supported by the MySQL provider's migrations generator).
            var budgets = CollectKeyBudgets(entityType);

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

                if (property.ClrType != typeof(string))
                {
                    continue;
                }

                if (budgets.TryGetValue(property.Name, out var budget))
                {
                    // Referenced by a key or index: bound it to the share of the
                    // key's byte budget that this column gets.
                    if (property.GetMaxLength() is null || property.GetMaxLength() > budget)
                    {
                        property.SetMaxLength(budget);
                    }

                    // Drop any explicit column type so the provider emits the
                    // varchar(n) that matches the length.
                    property.SetColumnType(null);
                    boundedStringCount++;
                }
                else if (property.GetContainingKeys().Any() || property.GetContainingForeignKeys().Any())
                {
                    // Key/FK column that the budget pass did not reach (no
                    // strings to share a budget with): keep it as a varchar.
                    property.SetColumnType(null);
                }
                else if (property.Name is "Type" or "MediaType")
                {
                    // Enum names, short by construction, but compared against
                    // collection parameters - they must stay a bounded varchar
                    // so the provider can infer the element type mapping.
                    if (property.GetMaxLength() is null)
                    {
                        property.SetMaxLength(128);
                    }
                }
                else
                {
                    // SQLite does not enforce string lengths, so real Jellyfin
                    // data routinely exceeds the model's declared max lengths.
                    // Not indexed, so longtext is safe and lossless.
                    property.SetColumnType("longtext");
                }
            }
        }

        Console.Error.WriteLine(
            $"[Jellyfin.Plugin.MySql] Model customized: {entityCount} entities, {boundedStringCount} indexed string columns bounded to fit InnoDB's key limit.");
    }

    /// <summary>
    /// Works out, per string column, the largest length that keeps every key
    /// and index referencing it inside <see cref="MaxKeyBytes"/>.
    /// </summary>
    private static Dictionary<string, int> CollectKeyBudgets(IReadOnlyEntityType entityType)
    {
        var budgets = new Dictionary<string, int>(StringComparer.Ordinal);

        var keyAndIndexProperties = entityType.GetKeys().Select(k => (IReadOnlyList<IReadOnlyProperty>)k.Properties)
            .Concat(entityType.GetIndexes().Select(i => (IReadOnlyList<IReadOnlyProperty>)i.Properties));

        foreach (var properties in keyAndIndexProperties)
        {
            var stringNames = new List<string>();
            var nonStringBytes = 0;

            foreach (var property in properties)
            {
                var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                if (clrType == typeof(string))
                {
                    stringNames.Add(property.Name);
                }
                else if (clrType == typeof(Guid))
                {
                    // char(36) under utf8mb4 - bytes, not characters.
                    nonStringBytes += GuidChars * BytesPerChar;
                }
                else
                {
                    nonStringBytes += NonStringColumnBytes;
                }
            }

            if (stringNames.Count == 0)
            {
                continue;
            }

            var budget = Math.Max(MinBudgetChars, (MaxKeyBytes - nonStringBytes) / BytesPerChar / stringNames.Count);

            // A column can appear in several keys/indexes; honour the tightest.
            foreach (var name in stringNames)
            {
                if (!budgets.TryGetValue(name, out var existing) || budget < existing)
                {
                    budgets[name] = budget;
                }
            }
        }

        return budgets;
    }
}
