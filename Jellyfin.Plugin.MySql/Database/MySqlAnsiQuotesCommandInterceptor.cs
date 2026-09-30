using System;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Jellyfin.Plugin.MySql.Database;

/// <summary>
/// Some Jellyfin code migrations run raw SQL written for SQLite with ANSI
/// double-quoted identifiers (e.g. StripEmbeddedLinkedChildren:
/// <c>UPDATE "BaseItems" SET "Data" = json_remove(...)</c>). Without the
/// ANSI_QUOTES sql_mode MySQL/MariaDB read "BaseItems" as a string literal and
/// the statement fails, aborting server startup.
/// This interceptor enables ANSI_QUOTES for the session before any command
/// containing a double quote. Pomelo itself only emits backtick identifiers
/// and single-quoted literals, so the mode does not change the meaning of its
/// SQL; the pooled connection reset clears it again.
/// </summary>
internal sealed class MySqlAnsiQuotesCommandInterceptor : DbCommandInterceptor
{
    private const string EnableAnsiQuotes = "SET SESSION sql_mode = CONCAT_WS(',', NULLIF(@@SESSION.sql_mode, ''), 'ANSI_QUOTES');\n";

    public static MySqlAnsiQuotesCommandInterceptor Instance { get; } = new();

    public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
    {
        if (result.CommandText.Contains('"', StringComparison.Ordinal)
            && !result.CommandText.StartsWith(EnableAnsiQuotes, StringComparison.Ordinal))
        {
            result.CommandText = EnableAnsiQuotes + result.CommandText;
        }

        return result;
    }
}
