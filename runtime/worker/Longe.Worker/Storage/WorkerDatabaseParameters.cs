using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Storage;

internal static class WorkerDatabaseParameters
{
    // Keep the SQLite UTC representation stable. PostgreSQL receives real timestamptz,
    // bool and bytea parameters. No string substitution is used for stored values.
    internal static void Bind(this DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value switch
        {
            DateTimeOffset time when command is SqliteCommand =>
                time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset time => time.UtcDateTime,
            bool flag when command is SqliteCommand => flag ? 1 : 0,
            _ => value ?? DBNull.Value
        };
        command.Parameters.Add(parameter);
    }
}
