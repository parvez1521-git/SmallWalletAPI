namespace SmallWallet.Api.Models;

public sealed record CreateAccountRequest(string OwnerName);

public sealed record DepositRequest(long AmountPaise);

public sealed record TransferRequest(string FromAccountId, string ToAccountId, long AmountPaise);

public sealed record AccountResponse(
    string Id,
    string OwnerName,
    long BalancePaise,
    DateTimeOffset CreatedAt);

public sealed record DepositResponse(
    string EntryId,
    string AccountId,
    long AmountPaise,
    long BalancePaise,
    DateTimeOffset CreatedAt);

public sealed record TransferResponse(
    string TransferId,
    string FromAccountId,
    string ToAccountId,
    long AmountPaise,
    long FromBalancePaise,
    long ToBalancePaise,
    DateTimeOffset CreatedAt);

public sealed record WalletError(int StatusCode, string Title, string Detail);

public sealed record WalletResult<T>(bool IsSuccess, T? Value, WalletError? Error, int StatusCode)
{
    public static WalletResult<T> Success(T value, int statusCode = StatusCodes.Status200OK) =>
        new(true, value, null, statusCode);

    public static WalletResult<T> Failure(int statusCode, string title, string detail) =>
        new(false, default, new WalletError(statusCode, title, detail), statusCode);
}
