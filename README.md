# SmallWalletAPI

A small, correctness-first wallet REST API built with **ASP.NET Core (.NET 10 / C#)** and **SQLite**. Accounts store balances in **integer paise (`Int64`)**, and deposits and transfers execute atomically so balances never drop below zero and money is never created or lost.

---

## Features

### Core
- **Create Account** (`POST /accounts`) — initializes an account with `0` paise.
- **Deposit** (`POST /accounts/{id}/deposits`) — credits an account with a positive paise amount.
- **Transfer** (`POST /transfers`) — atomically moves paise between two accounts, refusing overdrafts (`409 Conflict`) so no balance ever goes below zero.
- **Read Balance** (`GET /accounts/{id}`) — returns the account and its current `balancePaise`.

### Stretches Included
- **Idempotency Keys (`Idempotency-Key` header)** — supported on deposits and transfers and persisted in the same SQLite transaction as the balance change. Replaying a request with the same key and payload returns the original result without applying the operation twice; reusing a key with different parameters returns `409 Conflict`.
- **Concurrency Safety** — guarded SQL debits (`WHERE balance_paise >= @amount`), `BEGIN IMMEDIATE` SQLite transactions (`IsolationLevel.Serializable, deferred: false`), and an in-process write lock keep concurrent transfers consistent with zero lost or created paise.
- **Restart Persistence** — backed by a local SQLite database (`wallet.db` in WAL mode) with a `CHECK (balance_paise >= 0)` database constraint.

---

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (verified with `10.0.400`)

---

## How to Run the API

From the repository root (`SmallWalletAPI`):

```bash
dotnet run --project src/SmallWallet.Api
```

By default (from `src/SmallWallet.Api/Properties/launchSettings.json`), the API listens on:
- HTTP: `http://localhost:5282`
- HTTPS profile (`--launch-profile https`): `https://localhost:7184` and `http://localhost:5282`
- Health check: `GET http://localhost:5282/health`
- OpenAPI specification (Development): `GET http://localhost:5282/openapi/v1.json`

The SQLite database path is configured in `src/SmallWallet.Api/appsettings.json` (`ConnectionStrings:WalletDb`, defaulting to `Data Source=wallet.db`).

---

## How to Run Tests

Run the full unit and integration test suite from the repository root:

```bash
dotnet test
```

### What the Tests Cover

1. **Unit Tests (`tests/SmallWallet.Tests/WalletServiceUnitTests.cs`)** — test `WalletService` directly against temporary SQLite databases:
   - Valid transfer updates source and destination balances accurately.
   - Insufficient-funds transfer is refused (`409 Conflict`) and leaves balances unchanged.
   - Transferring the exact full balance succeeds and leaves `0` paise.
   - Input validation rejects blank owner names, non-positive amounts (`<= 0`), self-transfers, and non-existent accounts.
2. **Integration Tests (`tests/SmallWallet.Tests/WalletApiIntegrationTests.cs`)** — boot the full ASP.NET Core HTTP pipeline with `WebApplicationFactory<Program>`:
   - End-to-end `POST /accounts` → `POST /accounts/{id}/deposits` → `POST /transfers` → `GET /accounts/{id}`.
   - Insufficient-funds transfer returns `409 Conflict` and preserves balances.
   - Replaying `Idempotency-Key` on deposits and transfers applies once; reusing the same key with a modified payload returns `409 Conflict`.
   - **Concurrent transfers:** 60 parallel transfers via `Task.WhenAll` (including competing overdraft attempts) verify exact conservation of total paise and zero negative balances.
   - **Restart persistence:** Disposes one `WebApplicationFactory<Program>` instance and boots a fresh one pointing to the same SQLite file to verify balances survive restarts.

---

## API Reference

All errors follow RFC 9457 `ProblemDetails`.

| Method & Path | Description | Request Body | Success | Error Codes |
| :--- | :--- | :--- | :--- | :--- |
| `POST /accounts` | Create an account (`0` paise) | `{ "ownerName": "Alice" }` | `201 Created` | `400` |
| `GET /accounts/{id}` | Read account & balance | — | `200 OK` | `400`, `404` |
| `POST /accounts/{id}/deposits` | Deposit paise *(optional `Idempotency-Key` header)* | `{ "amountPaise": 10000 }` | `200 OK` | `400`, `404`, `409` |
| `POST /transfers` | Transfer paise *(optional `Idempotency-Key` header)* | `{ "fromAccountId": "...", "toAccountId": "...", "amountPaise": 3500 }` | `200 OK` | `400`, `404`, `409` |
| `GET /health` | Liveness check | — | `200 OK` | — |

---

## Quick Usage Examples

### PowerShell

```powershell
$base = "http://localhost:5282"

# 1. Create two accounts
$alice = Invoke-RestMethod -Method Post "$base/accounts" -ContentType "application/json" -Body '{"ownerName":"Alice"}'
$bob   = Invoke-RestMethod -Method Post "$base/accounts" -ContentType "application/json" -Body '{"ownerName":"Bob"}'

# 2. Deposit 10,000 paise (₹100) into Alice's account
Invoke-RestMethod -Method Post "$base/accounts/$($alice.id)/deposits" `
  -Headers @{ "Idempotency-Key" = "dep-alice-1" } `
  -ContentType "application/json" `
  -Body '{"amountPaise":10000}'

# 3. Transfer 3,500 paise (₹35) from Alice to Bob
Invoke-RestMethod -Method Post "$base/transfers" `
  -Headers @{ "Idempotency-Key" = "xfer-1" } `
  -ContentType "application/json" `
  -Body (@{
    fromAccountId = $alice.id
    toAccountId   = $bob.id
    amountPaise   = 3500
  } | ConvertTo-Json)

# 4. Read updated balances
Invoke-RestMethod "$base/accounts/$($alice.id)"
Invoke-RestMethod "$base/accounts/$($bob.id)"
```

### curl

```bash
# Create accounts
curl -s -X POST http://localhost:5282/accounts \
  -H "Content-Type: application/json" \
  -d '{"ownerName":"Alice"}'

curl -s -X POST http://localhost:5282/accounts \
  -H "Content-Type: application/json" \
  -d '{"ownerName":"Bob"}'

# Deposit 10000 paise
curl -s -X POST http://localhost:5282/accounts/<ALICE_ID>/deposits \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: dep-1" \
  -d '{"amountPaise":10000}'

# Transfer 3500 paise
curl -s -X POST http://localhost:5282/transfers \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: xfer-1" \
  -d '{"fromAccountId":"<ALICE_ID>","toAccountId":"<BOB_ID>","amountPaise":3500}'

# Read balance
curl -s http://localhost:5282/accounts/<ALICE_ID>
```

---

## Project Structure

```text
SmallWalletAPI/
├── .gitignore
├── README.md
├── SmallWallet.slnx
├── src/
│   └── SmallWallet.Api/
│       ├── Program.cs
│       ├── appsettings.json
│       ├── Data/
│       │   └── WalletDb.cs
│       ├── Endpoints/
│       │   └── WalletEndpoints.cs
│       ├── Models/
│       │   └── WalletContracts.cs
│       └── Services/
│           └── WalletService.cs
└── tests/
    └── SmallWallet.Tests/
        ├── SmallWallet.Tests.csproj
        ├── WalletServiceUnitTests.cs
        └── WalletApiIntegrationTests.cs
```
