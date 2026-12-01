using Microsoft.AspNetCore.Mvc;
using SmallWallet.Api.Models;
using SmallWallet.Api.Services;

namespace SmallWallet.Api.Endpoints;

public static class WalletEndpoints
{
    public static IEndpointRouteBuilder MapWalletEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/accounts", async (
            CreateAccountRequest request,
            WalletService wallet,
            CancellationToken ct) =>
        {
            var result = await wallet.CreateAccountAsync(request, ct);
            return ToHttpResult(result, account => Results.Created($"/accounts/{account.Id}", account));
        })
        .WithName("CreateAccount")
        .Produces<AccountResponse>(StatusCodes.Status201Created)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/accounts/{id}", async (
            string id,
            WalletService wallet,
            CancellationToken ct) =>
        {
            var result = await wallet.GetAccountAsync(id, ct);
            return ToHttpResult(result, account => Results.Ok(account));
        })
        .WithName("GetAccount")
        .Produces<AccountResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/accounts/{id}/deposits", async (
            string id,
            DepositRequest request,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            WalletService wallet,
            CancellationToken ct) =>
        {
            var result = await wallet.DepositAsync(id, request, idempotencyKey, ct);
            return ToHttpResult(result, deposit => Results.Ok(deposit));
        })
        .WithName("DepositToAccount")
        .Produces<DepositResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        app.MapPost("/transfers", async (
            TransferRequest request,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            WalletService wallet,
            CancellationToken ct) =>
        {
            var result = await wallet.TransferAsync(request, idempotencyKey, ct);
            return ToHttpResult(result, transfer => Results.Ok(transfer));
        })
        .WithName("TransferBetweenAccounts")
        .Produces<TransferResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static IResult ToHttpResult<T>(WalletResult<T> result, Func<T, IResult> onSuccess) =>
        result.IsSuccess
            ? onSuccess(result.Value!)
            : Results.Problem(
                statusCode: result.Error!.StatusCode,
                title: result.Error.Title,
                detail: result.Error.Detail);
}
