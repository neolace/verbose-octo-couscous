using System.Data;
using System.Data.Common;
using AdoNetCore.AseClient;

namespace SybaseToAurora.Function.Data;

/// <summary>Opens a forward-only, streaming reader over the configured Sybase query.</summary>
public sealed class SybaseReader : IAsyncDisposable
{
    private readonly AseConnection _connection;
    private readonly AseCommand _command;

    private SybaseReader(AseConnection connection, AseCommand command, DbDataReader reader)
    {
        _connection = connection;
        _command = command;
        Reader = reader;
    }

    public DbDataReader Reader { get; }

    public static async Task<SybaseReader> OpenAsync(
        string connectionString, string query, int commandTimeoutSeconds, CancellationToken ct)
    {
        var connection = new AseConnection(connectionString);
        AseCommand? command = null;
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

            // The query text comes from deployment configuration, never from the invocation payload.
#pragma warning disable CA2100
            command = new AseCommand(query, connection)
#pragma warning restore CA2100
            {
                CommandType = CommandType.Text,
                CommandTimeout = commandTimeoutSeconds,
            };

            // Read committed by default; the query owns any isolation hints.
            var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct).ConfigureAwait(false);
            return new SybaseReader(connection, command, reader);
        }
        catch
        {
            if (command is not null)
            {
                await command.DisposeAsync().ConfigureAwait(false);
            }

            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Reader.DisposeAsync().ConfigureAwait(false);
        await _command.DisposeAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
    }
}
