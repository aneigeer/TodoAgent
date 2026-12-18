using System.Data;
using Microsoft.Data.Sqlite;
using Serilog;

namespace TodoAgent.Infrastructure.Persistence;

/// <summary>
/// Manages SQLite connection lifecycle, WAL activation, and BEGIN IMMEDIATE write transactions.
/// </summary>
internal sealed class SqliteConnectionContext : IDisposable
{
    public const int CurrentSchemaVersion = SqliteSchema.CurrentVersion;

    private readonly string _connectionString;
    private readonly bool _isInMemory;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _memoryConnectionGate = new(1, 1);
    private SqliteConnection? _sharedMemoryConnection;

    public SqliteConnectionContext(string connectionString, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string cannot be empty.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _isInMemory = connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase);
        _logger = logger;
    }

    public async Task InitializeSchemaAsync(CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(async connection =>
        {
            if (!_isInMemory)
            {
                await using var walCmd = connection.CreateCommand();
                walCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
                await walCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await SqliteSchema.EnsureLatestAsync(connection, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        _logger?.Information(
            "SQLite Todo repository initialized (InMemory={IsInMemory}, SchemaVersion={Version})",
            _isInMemory,
            CurrentSchemaVersion);
    }

    public static SqliteTransaction BeginImmediateTransaction(SqliteConnection connection) =>
        connection.BeginTransaction(IsolationLevel.Serializable, deferred: false);

    public Task WriteAsync(
        Func<SqliteConnection, SqliteTransaction, Task> action, CancellationToken cancellationToken) =>
        WriteAsync(async (connection, transaction) =>
        {
            await action(connection, transaction).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task<T> WriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, Task<T>> action, CancellationToken cancellationToken) =>
        ExecuteAsync(async connection =>
        {
            await using var transaction = BeginImmediateTransaction(connection);
            try
            {
                var result = await action(connection, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }, cancellationToken);

    public async Task ExecuteAsync(
        Func<SqliteConnection, Task> action,
        CancellationToken cancellationToken)
    {
        _ = await ExecuteAsync(async connection =>
        {
            await action(connection).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<T> ExecuteAsync<T>(
        Func<SqliteConnection, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (_isInMemory)
        {
            await _memoryConnectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_sharedMemoryConnection is null)
                {
                    _sharedMemoryConnection = new SqliteConnection(_connectionString);
                    await _sharedMemoryConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    await ApplyPerConnectionPragmasAsync(_sharedMemoryConnection, isInMemory: true, cancellationToken)
                        .ConfigureAwait(false);
                }

                return await action(_sharedMemoryConnection).ConfigureAwait(false);
            }
            finally
            {
                _memoryConnectionGate.Release();
            }
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ApplyPerConnectionPragmasAsync(connection, isInMemory: false, cancellationToken).ConfigureAwait(false);
        return await action(connection).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _sharedMemoryConnection?.Dispose();
        _memoryConnectionGate.Dispose();
    }

    private static async Task ApplyPerConnectionPragmasAsync(
        SqliteConnection connection,
        bool isInMemory,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = isInMemory
            ? "PRAGMA foreign_keys = ON;"
            : "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
