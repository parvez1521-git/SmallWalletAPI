using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using SmallWallet.Api.Data;
using SmallWallet.Api.Models;
using SmallWallet.Api.Services;

namespace SmallWallet.Tests;

public sealed class WalletServiceUnitTests : IAsyncLifetime, IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"smallwallet-unit-{Guid.NewGuid():N}.db");
    private readonly WalletDb _db;
    private readonly WalletService _service;

    public WalletServiceUnitTests()
    {
        _db = new WalletDb($"Data Source={_dbPath}");
        _service = new WalletService(_db);
    }

    public Task InitializeAsync() => _db.InitializeAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        DeleteIfExists(_dbPath);
        DeleteIfExists(_dbPath + "-wal");
        DeleteIfExists(_dbPath + "-shm");
    }

    [Fact]
    public async Task Transfer_Succeeds_WhenSourceHasSufficientBalance()
    {
        var alice = (await _service.CreateAccountAsync(new CreateAccountRequest("Alice"))).Value!;
        var bob = (await _service.CreateAccountAsync(new CreateAccountRequest("Bob"))).Value!;

        await _service.DepositAsync(alice.Id, new DepositRequest(10_000));

        var transfer = await _service.TransferAsync(new TransferRequest(alice.Id, bob.Id, 3_500));

        Assert.True(transfer.IsSuccess);
        Assert.Equal(6_500, transfer.Value!.FromBalancePaise);
        Assert.Equal(3_500, transfer.Value.ToBalancePaise);

        var aliceAfter = (await _service.GetAccountAsync(alice.Id)).Value!;
        var bobAfter = (await _service.GetAccountAsync(bob.Id)).Value!;
        Assert.Equal(6_500, aliceAfter.BalancePaise);
        Assert.Equal(3_500, bobAfter.BalancePaise);
    }

    [Fact]
    public async Task Transfer_IsRefused_WhenInsufficientBalance_AndBalancesRemainUnchanged()
    {
        var alice = (await _service.CreateAccountAsync(new CreateAccountRequest("Alice"))).Value!;
        var bob = (await _service.CreateAccountAsync(new CreateAccountRequest("Bob"))).Value!;

        await _service.DepositAsync(alice.Id, new DepositRequest(2_000));

        var transfer = await _service.TransferAsync(new TransferRequest(alice.Id, bob.Id, 2_500));

        Assert.False(transfer.IsSuccess);
        Assert.Equal(StatusCodes.Status409Conflict, transfer.StatusCode);

        var aliceAfter = (await _service.GetAccountAsync(alice.Id)).Value!;
        var bobAfter = (await _service.GetAccountAsync(bob.Id)).Value!;
        Assert.Equal(2_000, aliceAfter.BalancePaise);
        Assert.Equal(0, bobAfter.BalancePaise);
    }

    [Fact]
    public async Task Transfer_ExactBalance_Succeeds_AndLeavesZero()
    {
        var alice = (await _service.CreateAccountAsync(new CreateAccountRequest("Alice"))).Value!;
        var bob = (await _service.CreateAccountAsync(new CreateAccountRequest("Bob"))).Value!;

        await _service.DepositAsync(alice.Id, new DepositRequest(5_000));

        var transfer = await _service.TransferAsync(new TransferRequest(alice.Id, bob.Id, 5_000));

        Assert.True(transfer.IsSuccess);
        Assert.Equal(0, (await _service.GetAccountAsync(alice.Id)).Value!.BalancePaise);
        Assert.Equal(5_000, (await _service.GetAccountAsync(bob.Id)).Value!.BalancePaise);
    }

    [Fact]
    public async Task Validation_RejectsInvalidInputs_SelfTransfer_AndMissingAccounts()
    {
        var blankName = await _service.CreateAccountAsync(new CreateAccountRequest("   "));
        Assert.False(blankName.IsSuccess);
        Assert.Equal(StatusCodes.Status400BadRequest, blankName.StatusCode);

        var alice = (await _service.CreateAccountAsync(new CreateAccountRequest("Alice"))).Value!;
        var bob = (await _service.CreateAccountAsync(new CreateAccountRequest("Bob"))).Value!;

        var zeroDeposit = await _service.DepositAsync(alice.Id, new DepositRequest(0));
        Assert.Equal(StatusCodes.Status400BadRequest, zeroDeposit.StatusCode);

        var negativeDeposit = await _service.DepositAsync(alice.Id, new DepositRequest(-100));
        Assert.Equal(StatusCodes.Status400BadRequest, negativeDeposit.StatusCode);

        await _service.DepositAsync(alice.Id, new DepositRequest(1_000));

        var selfTransfer = await _service.TransferAsync(new TransferRequest(alice.Id, alice.Id, 100));
        Assert.Equal(StatusCodes.Status400BadRequest, selfTransfer.StatusCode);

        var zeroTransfer = await _service.TransferAsync(new TransferRequest(alice.Id, bob.Id, 0));
        Assert.Equal(StatusCodes.Status400BadRequest, zeroTransfer.StatusCode);

        var missingSource = await _service.TransferAsync(new TransferRequest("missing", bob.Id, 100));
        Assert.Equal(StatusCodes.Status404NotFound, missingSource.StatusCode);

        var missingDestination = await _service.TransferAsync(new TransferRequest(alice.Id, "missing", 100));
        Assert.Equal(StatusCodes.Status404NotFound, missingDestination.StatusCode);
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
