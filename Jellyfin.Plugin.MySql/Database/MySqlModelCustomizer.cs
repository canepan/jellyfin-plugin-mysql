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
    private const int MaxIndexBytes = 3000; // headroom below InnoDB's 3072 limit
    private const int BytesPerChar = 4;     // utf8mb4
    private const int GuidBytes = 36;       // Guids map to char(36)

    public MySqlModelCustomizer(ModelCustomizerDependencies dependencies)
        : base(dependencies)
    {
    }

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        // Runs JellyfinDbContext.OnModelCreating + entity configurations first.
        base.Customize(modelBuilder, context);

        var entityCount = 0;
        var prefixedIndexes = 0;

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            entityCount++;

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

                // SQLite does not enforce string lengths, so real Jellyfin data
                // routinely exceeds the model's declared max lengths (and
                // Pomelo's varchar(255) default for indexed strings). Store
                // strings as longtext to match SQLite semantics - except key
                // and FK columns (MySQL requires varchar there) and enum-name
                // columns (Type/MediaType), which are short by construction
                // and are compared against collection parameters: Pomelo's
                // JSON_TABLE translation cannot infer element type mappings
                // from longtext columns, breaking queries like /Items/Resume.
                if (property.ClrType == typeof(string)
                    && !property.GetContainingKeys().Any()
                    && !property.GetContainingForeignKeys().Any())
                {
                    if (property.Name is "Type" or "MediaType")
                    {
                        if (property.GetMaxLength() is null)
                        {
                            property.SetMaxLength(128);
                        }
                    }
                    else
                    {
                        property.SetColumnType("longtext");
                    }
                }
            }

            // String columns inside primary/alternate keys cannot be longtext
            // (InnoDB keys cannot use prefixed TEXT), so they stay varchar -
            // but Pomelo's 255 default is too short for real data (e.g.
            // PeopleBaseItemMap.Role). Give them the largest length the key's
            // 3072-byte budget allows.
            foreach (var key in entityType.GetKeys())
            {
                var keyProperties = key.Properties;
                var keyStringPositions = new List<int>();
                var keyNonStringBytes = 0;
                for (var i = 0; i < keyProperties.Count; i++)
                {
                    var clrType = Nullable.GetUnderlyingType(keyProperties[i].ClrType) ?? keyProperties[i].ClrType;
                    if (clrType == typeof(string))
                    {
                        keyStringPositions.Add(i);
                    }
                    else if (clrType == typeof(Guid))
                    {
                        keyNonStringBytes += GuidBytes;
                    }
                    else
                    {
                        keyNonStringBytes += 8;
                    }
                }

                if (keyStringPositions.Count == 0)
                {
                    continue;
                }

                var keyBudgetChars = Math.Max(32, (MaxIndexBytes - keyNonStringBytes) / BytesPerChar / keyStringPositions.Count);
                foreach (var i in keyStringPositions)
                {
                    var maxLength = keyProperties[i].GetMaxLength();
                    if (maxLength is null || maxLength > keyBudgetChars)
                    {
                        keyProperties[i].SetMaxLength(keyBudgetChars);
                    }
                }
            }

            // InnoDB cannot index text columns without a prefix length, and
            // caps index keys at 3072 bytes. Budget each index: every text
            // column gets a prefix; varchar columns get one only if they
            // exceed their share.
            foreach (var index in entityType.GetIndexes())
            {
                // MySQL/MariaDB have no partial indexes, and Jellyfin's filters
                // are SQLite syntax ("PrimaryVersionId" IS NULL ...): index all rows.
                index.SetFilter(null);

                if (ApplyPrefixLengths(index))
                {
                    prefixedIndexes++;
                }
            }
        }

        Console.Error.WriteLine(
            $"[Jellyfin.Plugin.MySql] Model customized: {entityCount} entities, {prefixedIndexes} indexes got prefix lengths.");
    }

    private static bool ApplyPrefixLengths(IMutableIndex index)
    {
        // Effective indexable length for varchar columns kept by the
        // key/FK guard (Pomelo defaults unbounded indexed strings to 255).
        const int PomeloDefaultIndexedStringLength = 255;

        var properties = index.Properties;
        var stringPositions = new List<int>();
        var mandatoryPrefix = new bool[properties.Count]; // text columns MUST have one
        var effectiveChars = new int[properties.Count];
        var nonStringBytes = 0;
        for (var i = 0; i < properties.Count; i++)
        {
            var clrType = Nullable.GetUnderlyingType(properties[i].ClrType) ?? properties[i].ClrType;
            if (clrType == typeof(string))
            {
                stringPositions.Add(i);
                var columnType = properties[i].GetColumnType();
                if (columnType is not null && columnType.Contains("text", StringComparison.OrdinalIgnoreCase))
                {
                    mandatoryPrefix[i] = true;
                    effectiveChars[i] = int.MaxValue;
                }
                else
                {
                    effectiveChars[i] = properties[i].GetMaxLength() ?? PomeloDefaultIndexedStringLength;
                }
            }
            else if (clrType == typeof(Guid))
            {
                nonStringBytes += GuidBytes;
            }
            else
            {
                nonStringBytes += 8; // int/long/bool/DateTime/enum: safe upper bound
            }
        }

        if (stringPositions.Count == 0)
        {
            return false;
        }

        // Split the byte budget among the string columns. Text columns always
        // get a prefix (InnoDB cannot index them otherwise); varchar columns
        // only when they exceed their share.
        var budgetCharsPerString = Math.Max(32, (MaxIndexBytes - nonStringBytes) / BytesPerChar / stringPositions.Count);
        var prefixLengths = new int[properties.Count];
        var needsPrefix = false;
        foreach (var i in stringPositions)
        {
            if (mandatoryPrefix[i] || effectiveChars[i] > budgetCharsPerString)
            {
                prefixLengths[i] = budgetCharsPerString;
                needsPrefix = true;
            }
        }

        if (!needsPrefix)
        {
            return false;
        }

        if (index.IsUnique)
        {
            Console.Error.WriteLine(
                $"[Jellyfin.Plugin.MySql] WARNING: unique index on {index.DeclaringEntityType.DisplayName()} " +
                $"({string.Join(", ", properties.Select(p => p.Name))}) uses a {budgetCharsPerString}-char prefix; " +
                "uniqueness is enforced on the prefix only.");
        }

        index.SetPrefixLength(prefixLengths);
        return true;
    }
}
