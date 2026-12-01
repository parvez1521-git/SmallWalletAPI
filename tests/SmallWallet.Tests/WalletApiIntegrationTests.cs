using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using SmallWallet.Api.Models;

namespace SmallWallet.Tests;

public sealed class WalletApiIntegrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"smallwallet-int-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        DeleteIfExists(_dbPath);
        DeleteIfExists(_dbPath + "-wal");
        DeleteIfExists(_dbPath + "-shm");
    }

    [Fact]
    public async Task CreateDepositTransferAndReadBalance_WorksEndToEnd()
    {
        await using var factory = CreateFactory(_dbPath);
        using var client = factory.CreateClient();

        var alice = await CreateAccountAsync(client, "Alice");
        var bob = await CreateAccountAsync(client, "Bob");

        Assert.Equal(0, alice.BalancePaise);
        Assert.Equal(0, bob.BalancePaise);

        var depositResp = await client.PostAsJsonAsync($"/accounts/{alice.Id}/deposits", new DepositRequest(25_000));
        Assert.Equal(HttpStatusCode.OK, depositResp.StatusCode);
        var deposit = await depositResp.Content.ReadFromJsonAsync<DepositResponse>();
        Assert.Equal(25_000, deposit!.BalancePaise);

        var transferResp = await client.PostAsJsonAsync("/transfers", new TransferRequest(alice.Id, bob.Id, 9_500));
        Assert.Equal(HttpStatusCode.OK, transferResp.StatusCode);
        var transfer = await transferResp.Content.ReadFromJsonAsync<TransferResponse>();
        Assert.Equal(15_500, transfer!.FromBalancePaise);
        Assert.Equal(9_500, transfer.ToBalancePaise);

        var aliceAfter = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{alice.Id}");
        var bobAfter = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{bob.Id}");
        Assert.Equal(15_500, aliceAfter!.BalancePaise);
        Assert.Equal(9_500, bobAfter!.BalancePaise);
    }

    [Fact]
    public async Task Transfer_InsufficientBalance_ReturnsConflict_AndDoesNotGoNegative()
    {
        await using var factory = CreateFactory(_dbPath);
        using var client = factory.CreateClient();

        var alice = await CreateAccountAsync(client, "Alice");
        var bob = await CreateAccountAsync(client, "Bob");
        await client.PostAsJsonAsync($"/accounts/{alice.Id}/deposits", new DepositRequest(1_000));

        var response = await client.PostAsJsonAsync("/transfers", new TransferRequest(alice.Id, bob.Id, 1_001));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        var aliceAfter = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{alice.Id}");
        var bobAfter = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{bob.Id}");
        Assert.Equal(1_000, aliceAfter!.BalancePaise);
        Assert.Equal(0, bobAfter!.BalancePaise);
    }

    [Fact]
    public async Task IdempotencyKey_ReplayedTransfer_AppliesOnce_AndRejectsPayloadMismatch()
    {
        await using var factory = CreateFactory(_dbPath);
        using var client = factory.CreateClient();

        var alice = await CreateAccountAsync(client, "Alice");
        var bob = await CreateAccountAsync(client, "Bob");
        await client.PostAsJsonAsync($"/accounts/{alice.Id}/deposits", new DepositRequest(10_000));

        const string key = "tx-order-123";
        var payload = new TransferRequest(alice.Id, bob.Id, 4_000);

        using var firstReq = new HttpRequestMessage(HttpMethod.Post, "/transfers")
        {
            Content = JsonContent.Create(payload)
        };
        firstReq.Headers.Add("Idempotency-Key", key);
        var firstResp = await client.SendAsync(firstReq);
        Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
        var firstBody = await firstResp.Content.ReadFromJsonAsync<TransferResponse>();

        // Replay exact same request with same key -> same transfer result, balance debited only once.
        using var replayReq = new HttpRequestMessage(HttpMethod.Post, "/transfers")
        {
            Content = JsonContent.Create(payload)
        };
        replayReq.Headers.Add("Idempotency-Key", key);
        var replayResp = await client.SendAsync(replayReq);
        Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
        var replayBody = await replayResp.Content.ReadFromJsonAsync<TransferResponse>();

        Assert.Equal(firstBody!.TransferId, replayBody!.TransferId);

        var aliceAfter = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{alice.Id}");
        var bobAfter = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{bob.Id}");
        Assert.Equal(6_000, aliceAfter!.BalancePaise);
        Assert.Equal(4_000, bobAfter!.BalancePaise);

        // Reuse same key with different amount -> 409 Conflict.
        using var mismatchReq = new HttpRequestMessage(HttpMethod.Post, "/transfers")
        {
            Content = JsonContent.Create(new TransferRequest(alice.Id, bob.Id, 500))
        };
        mismatchReq.Headers.Add("Idempotency-Key", key);
        var mismatchResp = await client.SendAsync(mismatchReq);
        Assert.Equal(HttpStatusCode.Conflict, mismatchResp.StatusCode);
    }

    [Fact]
    public async Task IdempotencyKey_ReplayedDeposit_AppliesOnce()
    {
        await using var factory = CreateFactory(_dbPath);
        using var client = factory.CreateClient();

        var alice = await CreateAccountAsync(client, "Alice");
        const string key = "dep-001";

        for (var i = 0; i < 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/accounts/{alice.Id}/deposits")
            {
                Content = JsonContent.Create(new DepositRequest(5_000))
            };
            req.Headers.Add("Idempotency-Key", key);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var aliceAfter = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{alice.Id}");
        Assert.Equal(5_000, aliceAfter!.BalancePaise);
    }

    [Fact]
    public async Task ConcurrentTransfers_ConserveTotalPaise_AndNeverTakeAnyBalanceBelowZero()
    {
        await using var factory = CreateFactory(_dbPath);
        using var client = factory.CreateClient();

        const int accountCount = 5;
        const long initialDepositPerAccount = 10_000;
        const long expectedTotalPaise = accountCount * initialDepositPerAccount;

        var accounts = new List<AccountResponse>(accountCount);
        for (var i = 0; i < accountCount; i++)
        {
            var acc = await CreateAccountAsync(client, $"User-{i}");
            await client.PostAsJsonAsync($"/accounts/{acc.Id}/deposits", new DepositRequest(initialDepositPerAccount));
            accounts.Add(acc);
        }

        // Launch 60 concurrent transfers (including competing overdraft attempts on account 0).
        var tasks = new List<Task<HttpResponseMessage>>();
        for (var i = 0; i < 60; i++)
        {
            var from = i < 20 ? accounts[0] : accounts[i % accountCount];
            var to = accounts[(i + 1) % accountCount];
            if (from.Id == to.Id)
            {
                to = accounts[(i + 2) % accountCount];
            }

            var amount = i < 20 ? 1_500L : 700L;
            tasks.Add(client.PostAsJsonAsync("/transfers", new TransferRequest(from.Id, to.Id, amount)));
        }

        var responses = await Task.WhenAll(tasks);

        foreach (var resp in responses)
        {
            Assert.True(
                resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
                $"Unexpected status code {resp.StatusCode}");
        }

        long actualTotalPaise = 0;
        foreach (var acc in accounts)
        {
            var latest = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{acc.Id}");
            Assert.NotNull(latest);
            Assert.True(latest!.BalancePaise >= 0, $"Account {acc.Id} went negative: {latest.BalancePaise}");
            actualTotalPaise += latest.BalancePaise;
        }

        Assert.Equal(expectedTotalPaise, actualTotalPaise);
    }

    [Fact]
    public async Task DataSurvivesRestart_WhenNewApplicationInstanceBootsAgainstSameDatabase()
    {
        string aliceId;
        string bobId;

        await using (var firstRun = CreateFactory(_dbPath))
        {
            using var client = firstRun.CreateClient();
            var alice = await CreateAccountAsync(client, "Alice");
            var bob = await CreateAccountAsync(client, "Bob");
            aliceId = alice.Id;
            bobId = bob.Id;

            await client.PostAsJsonAsync($"/accounts/{aliceId}/deposits", new DepositRequest(12_000));
            var transfer = await client.PostAsJsonAsync("/transfers", new TransferRequest(aliceId, bobId, 4_500));
            Assert.Equal(HttpStatusCode.OK, transfer.StatusCode);
        }

        // Simulate process restart by booting a brand-new WebApplicationFactory against the same SQLite file.
        await using (var secondRun = CreateFactory(_dbPath))
        {
            using var client = secondRun.CreateClient();
            var aliceAfterRestart = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{aliceId}");
            var bobAfterRestart = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{bobId}");

            Assert.NotNull(aliceAfterRestart);
            Assert.NotNull(bobAfterRestart);
            Assert.Equal(7_500, aliceAfterRestart!.BalancePaise);
            Assert.Equal(4_500, bobAfterRestart!.BalancePaise);
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(string dbPath) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:WalletDb"] = $"Data Source={dbPath}"
                });
            });
        });

    private static async Task<AccountResponse> CreateAccountAsync(HttpClient client, string ownerName)
    {
        var resp = await client.PostAsJsonAsync("/accounts", new CreateAccountRequest(ownerName));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
