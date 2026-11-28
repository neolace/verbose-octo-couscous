using System.Data.Common;
using System.Globalization;
using Npgsql;
using SybaseToAurora.Function.Audit;
using SybaseToAurora.Function.Hashing;

namespace SybaseToAurora.Function.Data;

/// <summary>A business column of the target table, with its PostgreSQL type name.</summary>
public sealed record TargetColumn(string Name, string DataType);

/// <summary>
/// Streams source rows into Aurora PostgreSQL as fast as the wire allows:
/// binary COPY into a transaction-scoped temp table, then one set-based
/// <c>INSERT … SELECT DISTINCT ON (row_hash) … ON CONFLICT (row_hash) DO NOTHING</c>.
/// The caller owns the transaction, so data and audit commit atomically.
/// </summary>
public static class AuroraWriter
{
    internal static readonly string[] MetadataColumns = ["row_hash", "run_id", "loaded_at"];

    private const string StagingTable = "etl_staging";

    public static async Task<IReadOnlyList<TargetColumn>> GetTargetColumnsAsync(
        NpgsqlConnection connection, string schema, string table, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using var cmd = new NpgsqlCommand(
            """
            SELECT column_name, udt_name
              FROM information_schema.columns
             WHERE table_schema = @schema AND table_name = @table
             ORDER BY ordinal_position
            """, connection);
        cmd.Parameters.AddWithValue("schema", schema);
        cmd.Parameters.AddWithValue("table", table);

        var all = new List<TargetColumn>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            all.Add(new TargetColumn(reader.GetString(0), reader.GetString(1)));
        }

        if (all.Count == 0)
        {
            throw new SchemaMismatchException($"Target table {schema}.{table} does not exist or is not visible.");
        }

        var missing = MetadataColumns.Where(m => all.All(c => c.Name != m)).ToArray();
        if (missing.Length > 0)
        {
            throw new SchemaMismatchException(
                $"Target table {schema}.{table} is missing required columns: {string.Join(", ", missing)}.");
        }

        return all.Where(c => !MetadataColumns.Contains(c.Name)).ToArray();
    }

    /// <summary>
    /// Maps source columns (by case-insensitive name) onto target columns. Every source column must
    /// exist in the target and every target business column must be supplied: a silent partial
    /// mapping would change what the row hash means.
    /// </summary>
    public static IReadOnlyList<TargetColumn> MapColumns(
        IReadOnlyList<string> sourceColumns, IReadOnlyList<TargetColumn> targetColumns)
    {
        ArgumentNullException.ThrowIfNull(sourceColumns);
        ArgumentNullException.ThrowIfNull(targetColumns);

        var byName = targetColumns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var mapped = new List<TargetColumn>(sourceColumns.Count);
        var unknown = new List<string>();

        foreach (var source in sourceColumns)
        {
            if (byName.TryGetValue(source, out var target))
            {
                mapped.Add(target);
            }
            else
            {
                unknown.Add(source);
            }
        }

        var unmapped = targetColumns.Select(c => c.Name)
            .Except(mapped.Select(m => m.Name), StringComparer.Ordinal)
            .ToArray();

        if (unknown.Count > 0 || unmapped.Length > 0)
        {
            throw new SchemaMismatchException(
                "Source query columns do not match the target table. " +
                $"Not in target: [{string.Join(", ", unknown)}]; not returned by query: [{string.Join(", ", unmapped)}].");
        }

        return mapped;
    }

    public static async Task<LoadResult> LoadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DbDataReader source,
        string schema,
        string table,
        Guid runId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(source);

        var sourceNames = Enumerable.Range(0, source.FieldCount).Select(source.GetName).ToArray();
        var targetColumns = await GetTargetColumnsAsync(connection, schema, table, ct).ConfigureAwait(false);
        var columns = MapColumns(sourceNames, targetColumns);

        var target = $"{Quote(schema)}.{Quote(table)}";
        var columnList = string.Join(", ", columns.Select(c => Quote(c.Name)));

        await using (var create = new NpgsqlCommand(
                         $"CREATE TEMP TABLE {StagingTable} ON COMMIT DROP AS " +
                         $"SELECT {columnList}, row_hash FROM {target} WITH NO DATA",
                         connection, transaction))
        {
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        long rowsRead = 0;
        ulong rowsStaged;
        using var hasher = new RowHasher(sourceNames);
        var values = new object?[source.FieldCount];

        await using (var importer = await connection.BeginBinaryImportAsync(
                         $"COPY {StagingTable} ({columnList}, row_hash) FROM STDIN (FORMAT BINARY)", ct)
                         .ConfigureAwait(false))
        {
            while (await source.ReadAsync(ct).ConfigureAwait(false))
            {
                source.GetValues(values!);
                for (var i = 0; i < values.Length; i++)
                {
                    if (values[i] is DBNull)
                    {
                        values[i] = null;
                    }
                }

                var hash = hasher.Hash(values);

                await importer.StartRowAsync(ct).ConfigureAwait(false);
                for (var i = 0; i < values.Length; i++)
                {
                    var value = Coerce(values[i], columns[i].DataType);
                    if (value is null)
                    {
                        await importer.WriteNullAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await importer.WriteAsync(value, columns[i].DataType, ct).ConfigureAwait(false);
                    }
                }

                await importer.WriteAsync(hash, "bytea", ct).ConfigureAwait(false);
                rowsRead++;
            }

            rowsStaged = await importer.CompleteAsync(ct).ConfigureAwait(false);
        }

        if ((long)rowsStaged != rowsRead)
        {
            throw new ReconciliationException(
                $"Read {rowsRead} rows from source but staged {rowsStaged}; aborting load.");
        }

        long inserted;
        await using (var insert = new NpgsqlCommand(
                         $"INSERT INTO {target} ({columnList}, row_hash, run_id) " +
                         $"SELECT DISTINCT ON (row_hash) {columnList}, row_hash, @run_id FROM {StagingTable} " +
                         "ON CONFLICT (row_hash) DO NOTHING",
                         connection, transaction))
        {
            insert.Parameters.AddWithValue("run_id", runId);
            inserted = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return new LoadResult(rowsRead, (long)rowsStaged, inserted);
    }

    /// <summary>Widens/narrows CLR values to what the target PostgreSQL type expects.</summary>
    internal static object? Coerce(object? value, string pgType) => value switch
    {
        null => null,
        _ => pgType switch
        {
            "int2" => Convert.ToInt16(value, CultureInfo.InvariantCulture),
            "int4" => Convert.ToInt32(value, CultureInfo.InvariantCulture),
            "int8" => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            "numeric" => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            "float4" => Convert.ToSingle(value, CultureInfo.InvariantCulture),
            "float8" => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            "bool" => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
            "text" or "varchar" or "bpchar" => Convert.ToString(value, CultureInfo.InvariantCulture),
            // Sybase datetime has no zone; timestamptz requires UTC. Source values are treated as UTC.
            "timestamptz" when value is DateTime { Kind: not DateTimeKind.Utc } dt =>
                DateTime.SpecifyKind(dt, DateTimeKind.Utc),
            _ => value,
        },
    };

    internal static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}

public sealed class SchemaMismatchException(string message) : Exception(message);

public sealed class ReconciliationException(string message) : Exception(message);
