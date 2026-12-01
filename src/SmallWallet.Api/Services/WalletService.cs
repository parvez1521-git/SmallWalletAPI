using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SmallWallet.Api.Data;
using SmallWallet.Api.Models;

namespace SmallWallet.Api.Services;

/// <summary>
/// Core wallet operations backed by atomic SQLite transactions and optional idempotency keys.
/// </summary>
public sealed class WalletService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WalletDb _db;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public WalletService(WalletDb db)
    {
        _db = db;
    }

    public async Task<WalletResult<AccountResponse>> CreateAccountAsync(
        CreateAccountRequest request,
        CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.OwnerName))
        {
            return WalletResult<AccountResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Invalid owner name",
                "OwnerName must be a non-empty string.");
        }

        var ownerName = request.OwnerName.Trim();
        var accountId = Guid.NewGuid().ToString("N");
        var createdAt = DateTimeOffset.UtcNow;

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var connection = await _db.OpenConnectionAsync(ct);
            await using var tx = connection.BeginTransaction(IsolationLevel.Serializable, deferred: false);

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO accounts (id, owner_name, balance_paise, created_at)
                VALUES (@id, @ownerName, 0, @createdAt);
                """;
            cmd.Parameters.AddWithValue("@id", accountId);
            cmd.Parameters.AddWithValue("@ownerName", ownerName);
            cmd.Parameters.AddWithValue("@createdAt", createdAt.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct);

            await tx.CommitAsync(ct);

            return WalletResult<AccountResponse>.Success(
                new AccountResponse(accountId, ownerName, 0, createdAt),
                StatusCodes.Status201Created);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WalletResult<AccountResponse>> GetAccountAsync(
        string accountId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return WalletResult<AccountResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Invalid account ID",
                "Account ID is required.");
        }

        await using var connection = await _db.OpenConnectionAsync(ct);
        var account = await ReadAccountAsync(connection, transaction: null, accountId.Trim(), ct);
        if (account is null)
        {
            return WalletResult<AccountResponse>.Failure(
                StatusCodes.Status404NotFound,
                "Account not found",
                $"Account '{accountId}' does not exist.");
        }

        return WalletResult<AccountResponse>.Success(account);
    }

    public async Task<WalletResult<DepositResponse>> DepositAsync(
        string accountId,
        DepositRequest request,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return WalletResult<DepositResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Invalid account ID",
                "Account ID is required.");
        }

        if (request is null || request.AmountPaise <= 0)
        {
            return WalletResult<DepositResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Invalid deposit amount",
                "AmountPaise must be greater than zero.");
        }

        var trimmedAccountId = accountId.Trim();
        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        var requestHash = ComputeHash($"DEPOSIT|{trimmedAccountId}|{request.AmountPaise}");

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var connection = await _db.OpenConnectionAsync(ct);
            await using var tx = connection.BeginTransaction(IsolationLevel.Serializable, deferred: false);

            if (normalizedKey is not null)
            {
                var replay = await TryGetIdempotentResultAsync<DepositResponse>(
                    connection, tx, "DEPOSIT", normalizedKey, requestHash, ct);
                if (replay is not null)
                {
                    return replay;
                }
            }

            var account = await ReadAccountAsync(connection, tx, trimmedAccountId, ct);
            if (account is null)
            {
                return WalletResult<DepositResponse>.Failure(
                    StatusCodes.Status404NotFound,
                    "Account not found",
                    $"Account '{trimmedAccountId}' does not exist.");
            }

            long updatedBalance;
            try
            {
                updatedBalance = checked(account.BalancePaise + request.AmountPaise);
            }
            catch (OverflowException)
            {
                return WalletResult<DepositResponse>.Failure(
                    StatusCodes.Status400BadRequest,
                    "Balance overflow",
                    "Deposit would exceed maximum supported balance.");
            }

            await using (var updateCmd = connection.CreateCommand())
            {
                updateCmd.Transaction = tx;
                updateCmd.CommandText = """
                    UPDATE accounts
                    SET balance_paise = balance_paise + @amount
                    WHERE id = @id;
                    """;
                updateCmd.Parameters.AddWithValue("@amount", request.AmountPaise);
                updateCmd.Parameters.AddWithValue("@id", trimmedAccountId);
                await updateCmd.ExecuteNonQueryAsync(ct);
            }

            var entryId = Guid.NewGuid().ToString("N");
            var createdAt = DateTimeOffset.UtcNow;

            await InsertLedgerEntryAsync(
                connection, tx, entryId, "DEPOSIT", fromAccountId: null, trimmedAccountId, request.AmountPaise, createdAt, ct);

            var response = new DepositResponse(entryId, trimmedAccountId, request.AmountPaise, updatedBalance, createdAt);

            if (normalizedKey is not null)
            {
                await SaveIdempotencyRecordAsync(
                    connection, tx, "DEPOSIT", normalizedKey, requestHash, StatusCodes.Status200OK, response, createdAt, ct);
            }

            await tx.CommitAsync(ct);
            return WalletResult<DepositResponse>.Success(response);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WalletResult<TransferResponse>> TransferAsync(
        TransferRequest request,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.FromAccountId) ||
            string.IsNullOrWhiteSpace(request.ToAccountId))
        {
            return WalletResult<TransferResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Invalid transfer accounts",
                "Both FromAccountId and ToAccountId are required.");
        }

        var fromId = request.FromAccountId.Trim();
        var toId = request.ToAccountId.Trim();

        if (string.Equals(fromId, toId, StringComparison.Ordinal))
        {
            return WalletResult<TransferResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Invalid self-transfer",
                "FromAccountId and ToAccountId must be different accounts.");
        }

        if (request.AmountPaise <= 0)
        {
            return WalletResult<TransferResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "Invalid transfer amount",
                "AmountPaise must be greater than zero.");
        }

        var normalizedKey = NormalizeIdempotencyKey(idempotencyKey);
        var requestHash = ComputeHash($"TRANSFER|{fromId}|{toId}|{request.AmountPaise}");

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var connection = await _db.OpenConnectionAsync(ct);
            await using var tx = connection.BeginTransaction(IsolationLevel.Serializable, deferred: false);

            if (normalizedKey is not null)
            {
                var replay = await TryGetIdempotentResultAsync<TransferResponse>(
                    connection, tx, "TRANSFER", normalizedKey, requestHash, ct);
                if (replay is not null)
                {
                    return replay;
                }
            }

            var fromAccount = await ReadAccountAsync(connection, tx, fromId, ct);
            if (fromAccount is null)
            {
                return WalletResult<TransferResponse>.Failure(
                    StatusCodes.Status404NotFound,
                    "Source account not found",
                    $"Source account '{fromId}' does not exist.");
            }

            var toAccount = await ReadAccountAsync(connection, tx, toId, ct);
            if (toAccount is null)
            {
                return WalletResult<TransferResponse>.Failure(
                    StatusCodes.Status404NotFound,
                    "Destination account not found",
                    $"Destination account '{toId}' does not exist.");
            }

            long newToBalance;
            try
            {
                newToBalance = checked(toAccount.BalancePaise + request.AmountPaise);
            }
            catch (OverflowException)
            {
                return WalletResult<TransferResponse>.Failure(
                    StatusCodes.Status400BadRequest,
                    "Balance overflow",
                    "Transfer would exceed maximum supported destination balance.");
            }

            // Guarded SQL update ensures balance can never go below zero.
            await using (var debitCmd = connection.CreateCommand())
            {
                debitCmd.Transaction = tx;
                debitCmd.CommandText = """
                    UPDATE accounts
                    SET balance_paise = balance_paise - @amount
                    WHERE id = @fromId AND balance_paise >= @amount;
                    """;
                debitCmd.Parameters.AddWithValue("@amount", request.AmountPaise);
                debitCmd.Parameters.AddWithValue("@fromId", fromId);

                var debitedRows = await debitCmd.ExecuteNonQueryAsync(ct);
                if (debitedRows == 0)
                {
                    return WalletResult<TransferResponse>.Failure(
                        StatusCodes.Status409Conflict,
                        "Insufficient balance",
                        $"Account '{fromId}' has {fromAccount.BalancePaise} paise, which is less than {request.AmountPaise} paise.");
                }
            }

            await using (var creditCmd = connection.CreateCommand())
            {
                creditCmd.Transaction = tx;
                creditCmd.CommandText = """
                    UPDATE accounts
                    SET balance_paise = balance_paise + @amount
                    WHERE id = @toId;
                    """;
                creditCmd.Parameters.AddWithValue("@amount", request.AmountPaise);
                creditCmd.Parameters.AddWithValue("@toId", toId);
                await creditCmd.ExecuteNonQueryAsync(ct);
            }

            var newFromBalance = fromAccount.BalancePaise - request.AmountPaise;
            var transferId = Guid.NewGuid().ToString("N");
            var createdAt = DateTimeOffset.UtcNow;

            await InsertLedgerEntryAsync(
                connection, tx, transferId, "TRANSFER", fromId, toId, request.AmountPaise, createdAt, ct);

            var response = new TransferResponse(
                transferId,
                fromId,
                toId,
                request.AmountPaise,
                newFromBalance,
                newToBalance,
                createdAt);

            if (normalizedKey is not null)
            {
                await SaveIdempotencyRecordAsync(
                    connection, tx, "TRANSFER", normalizedKey, requestHash, StatusCodes.Status200OK, response, createdAt, ct);
            }

            await tx.CommitAsync(ct);
            return WalletResult<TransferResponse>.Success(response);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<AccountResponse?> ReadAccountAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string accountId,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT id, owner_name, balance_paise, created_at
            FROM accounts
            WHERE id = @id;
            """;
        cmd.Parameters.AddWithValue("@id", accountId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new AccountResponse(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    private static async Task InsertLedgerEntryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        string kind,
        string? fromAccountId,
        string toAccountId,
        long amountPaise,
        DateTimeOffset createdAt,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO ledger_entries (id, kind, from_account_id, to_account_id, amount_paise, created_at)
            VALUES (@id, @kind, @fromId, @toId, @amount, @createdAt);
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@kind", kind);
        cmd.Parameters.AddWithValue("@fromId", (object?)fromAccountId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@toId", toAccountId);
        cmd.Parameters.AddWithValue("@amount", amountPaise);
        cmd.Parameters.AddWithValue("@createdAt", createdAt.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<WalletResult<T>?> TryGetIdempotentResultAsync<T>(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string operation,
        string key,
        string requestHash,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT request_hash, status_code, response_json
            FROM idempotency_records
            WHERE operation = @operation AND idempotency_key = @key;
            """;
        cmd.Parameters.AddWithValue("@operation", operation);
        cmd.Parameters.AddWithValue("@key", key);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var storedHash = reader.GetString(0);
        if (!string.Equals(storedHash, requestHash, StringComparison.Ordinal))
        {
            return WalletResult<T>.Failure(
                StatusCodes.Status409Conflict,
                "Idempotency key conflict",
                $"Idempotency-Key '{key}' was already used with different request parameters.");
        }

        var statusCode = reader.GetInt32(1);
        var responseJson = reader.GetString(2);
        var payload = JsonSerializer.Deserialize<T>(responseJson, JsonOptions)!;
        return WalletResult<T>.Success(payload, statusCode);
    }

    private static async Task SaveIdempotencyRecordAsync<T>(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string operation,
        string key,
        string requestHash,
        int statusCode,
        T response,
        DateTimeOffset createdAt,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO idempotency_records (operation, idempotency_key, request_hash, status_code, response_json, created_at)
            VALUES (@operation, @key, @hash, @statusCode, @responseJson, @createdAt);
            """;
        cmd.Parameters.AddWithValue("@operation", operation);
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@hash", requestHash);
        cmd.Parameters.AddWithValue("@statusCode", statusCode);
        cmd.Parameters.AddWithValue("@responseJson", JsonSerializer.Serialize(response, JsonOptions));
        cmd.Parameters.AddWithValue("@createdAt", createdAt.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string? NormalizeIdempotencyKey(string? idempotencyKey) =>
        string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();

    private static string ComputeHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
