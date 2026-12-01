using Microsoft.Data.Sqlite;

namespace SmallWallet.Api.Data;

/// <summary>
/// Manages SQLite connections and initializes the wallet schema with integrity constraints.
/// </summary>
public sealed class WalletDb
{
    private readonly string _connectionString;

    public WalletDb(IConfiguration configuration)
        : this(configuration.GetConnectionString("WalletDb") ?? "Data Source=wallet.db")
    {
    }

    public WalletDb(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString)
        {
            DefaultTimeout = 5
        };

        if (!string.IsNullOrWhiteSpace(builder.DataSource) &&
            builder.DataSource != ":memory:" &&
            !builder.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            var fullPath = Path.GetFullPath(builder.DataSource);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            builder.DataSource = fullPath;
        }

        _connectionString = builder.ToString();
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);

        await using var pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = """
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """;
        await pragmaCmd.ExecuteNonQueryAsync(ct);

        return connection;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;

            CREATE TABLE IF NOT EXISTS accounts (
                id TEXT PRIMARY KEY,
                owner_name TEXT NOT NULL,
                balance_paise INTEGER NOT NULL CHECK (balance_paise >= 0),
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ledger_entries (
                id TEXT PRIMARY KEY,
                kind TEXT NOT NULL CHECK (kind IN ('DEPOSIT', 'TRANSFER')),
                from_account_id TEXT NULL REFERENCES accounts(id),
                to_account_id TEXT NOT NULL REFERENCES accounts(id),
                amount_paise INTEGER NOT NULL CHECK (amount_paise > 0),
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS idempotency_records (
                operation TEXT NOT NULL,
                idempotency_key TEXT NOT NULL,
                request_hash TEXT NOT NULL,
                status_code INTEGER NOT NULL,
                response_json TEXT NOT NULL,
                created_at TEXT NOT NULL,
                PRIMARY KEY (operation, idempotency_key)
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
