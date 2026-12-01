# BankMicroServiceSolution – Folder Structure and API

A .NET 10 ASP.NET Core Web API (controller based) that debits a bank account only when the balance covers the amount, and publishes a withdrawal event to Amazon SNS once the debit has committed. Data lives in Microsoft SQL Server (locally, or Amazon RDS for SQL Server), accessed with Dapper.

The solution follows the layout of `DemoMicroServiceSolution` (one Web API project under a `/Microservices/` solution folder), without Docker: the API runs directly with `dotnet run` or from Visual Studio.

Setup, configuration and AWS RDS are covered in [02-setup-configuration-and-deployment.md](02-setup-configuration-and-deployment.md).

---

## 1. Folder structure

```
BankMicroServiceSolution/
├── BankMicroServiceSolution.slnx        Solution file (open this in Visual Studio – not the folder)
├── Directory.Build.props                Shared build settings: net10.0, nullable, SonarAnalyzer + .NET analyzers, warnings as errors
│
├── BankWithdrawalAPI/                   The microservice (Web API project)
│   ├── BankWithdrawalAPI.csproj         Packages, RootNamespace, UserSecretsId, InternalsVisibleTo for tests
│   ├── Program.cs                       Composition root: DI, options, middleware, MapControllers
│   ├── BankWithdrawalAPI.http           Ready-made requests for the VS / VS Code HTTP client
│   ├── appsettings.json                 Default config (connection string, limits, SNS, outbox)
│   ├── appsettings.Development.json     Development overrides (AWS profile/region, topic ARN)
│   ├── Properties/
│   │   └── launchSettings.json          http (5080) / https (7080) profiles, both Development
│   │
│   ├── Controllers/
│   │   └── BankController.cs            HTTP endpoints: POST withdraw, GET withdrawal by id
│   ├── Api/
│   │   ├── Contracts.cs                 WithdrawalRequest / WithdrawalResponse, [MoneyAmount], Idempotency-Key rules
│   │   └── DomainExceptionHandler.cs    Maps domain exceptions to ProblemDetails (404, 409, 400)
│   ├── Domain/
│   │   ├── Model.cs                     Records, enums and domain exceptions
│   │   ├── WithdrawalPolicy.cs          Pure business rules (status, limits, funds)
│   │   └── WithdrawalService.cs         The withdrawal workflow inside one DB transaction; BusinessDay (SAST day start)
│   ├── Persistence/
│   │   ├── SqlConnectionFactory.cs      Opens pooled SqlConnections from ConnectionStrings:Bank
│   │   ├── AccountRepository.cs         IAccountRepository: row-locked account read, guarded debit
│   │   ├── WithdrawalRepository.cs      IWithdrawalRepository: audit rows, idempotency lookup, daily total
│   │   └── OutboxRepository.cs          IOutboxRepository: append, claim batch, mark sent/failed
│   ├── Events/
│   │   ├── Events.cs                    WithdrawalCompletedEvent, OutboxMessage, IEventPublisher
│   │   ├── Log.cs                       Source-generated log messages with stable event ids (1000–1103)
│   │   ├── OutboxRelay.cs               Background service: outbox → SNS
│   │   ├── OutboxBackoff.cs             Exponential backoff while publishing fails
│   │   ├── SnsEventPublisher.cs         IEventPublisher implementation for Amazon SNS
│   │   └── WithdrawalMetrics.cs         OpenTelemetry counters (meter "Bank.Withdrawals")
│   └── Options/
│       └── WithdrawalOptions.cs         Strongly typed, validated config sections
│
├── db/
│   ├── V1__withdrawal_schema.sql        Production migration (run on RDS)
│   └── local/
│       ├── V0__local_accounts_and_seed.sql   LOCAL ONLY: creates the Bank DB + accounts table
│       └── seed.sql                          LOCAL ONLY: wipes data, inserts 4 test accounts
│
└── tests/
    ├── BankWithdrawalAPI.Tests/         xUnit unit tests (55): policy, validation, backoff, event contract, business day
    └── smoke-test.sh                    22 curl checks against a running API
```

### Layers and dependencies

```
Controllers (HTTP)  →  Domain (rules + workflow)  →  Persistence (SQL via Dapper)
                                     │
                                     └─ writes outbox row ─→ Events/OutboxRelay ─→ Amazon SNS
```

| Layer | Knows about | Does not know about |
|---|---|---|
| `Controllers/`, `Api/` | HTTP, status codes, request/response shapes | SQL, SNS |
| `Domain/` | Business rules, transaction workflow | HTTP |
| `Persistence/` | SQL Server tables (hand-written SQL via **Dapper**, not EF Core – see README §6.5) | HTTP, SNS |
| `Events/` | Outbox table, SNS | HTTP |

Namespaces stay `Bank.Withdrawals.*` (set with `<RootNamespace>` in the csproj) so the code matches the original `solution-dotnet` project file for file. The built assembly is `BankWithdrawalAPI.dll`.

---

## 2. API

Base path: **`/api/bank`** (from `[Route("api/[controller]")]` on `BankController`).

| Method | Route | Purpose |
|---|---|---|
| `POST` | `/api/bank/withdraw` | Withdraw money from an account |
| `GET` | `/api/bank/withdrawals/{id}` | Look up a withdrawal attempt by its id (reconciliation) |
| `GET` | `/health` | Liveness check |
| `GET` | `/openapi/v1.json` | OpenAPI document (Development only) |

Local URLs: `http://localhost:5080` (http profile) or `https://localhost:7080` (https profile). If the API comes up on port 5000, it was started without a launch profile and is not in Development mode – see the setup doc §3.2.

All errors use [RFC 9457 ProblemDetails](https://www.rfc-editor.org/rfc/rfc9457) (`application/problem+json`).

### 2.1 `POST /api/bank/withdraw`

**Headers**

| Header | Required | Rules |
|---|---|---|
| `Content-Type` | yes | `application/json` (anything else returns 415) |
| `Idempotency-Key` | yes | 8–64 characters from `A–Z a–z 0–9 . _ : -` (a UUID works), unique per intended withdrawal. Send the same key again when retrying. |

The request body may be at most 4 KB. Every response from this endpoint carries `Cache-Control: no-store`, so payment data is never cached by browsers or proxies.

**Body**

```json
{ "accountId": 1, "amount": 100.00 }
```

| Field | Type | Rules |
|---|---|---|
| `accountId` | integer | Required, ≥ 1 |
| `amount` | number | Required, > 0, at most 2 decimal places, at most 99 999 999 999 999 999.99 (the DECIMAL(19, 2) column limit) |

**Responses**

| Status | When | Body |
|---|---|---|
| `201 Created` | Withdrawal completed | `WithdrawalResponse`; `Location` header points to the GET route |
| `200 OK` | Same `Idempotency-Key` and same request sent again (retry) | The original `WithdrawalResponse`; no second debit |
| `400 Bad Request` | Missing/invalid field, missing or bad header, malformed JSON | `ValidationProblemDetails` with an `errors` map |
| `404 Not Found` | Account does not exist | ProblemDetails, title `Account not found` |
| `409 Conflict` | `Idempotency-Key` already used for a different account or amount | ProblemDetails, title `Idempotency key conflict` |
| `413 Payload Too Large` | Body larger than 4 KB | ProblemDetails |
| `415 Unsupported Media Type` | `Content-Type` is not `application/json` | ProblemDetails |
| `422 Unprocessable Entity` | A business rule rejected the withdrawal | ProblemDetails with `reason` and `withdrawalId` |

**Example – success (201)**

```http
POST /api/bank/withdraw
Content-Type: application/json
Idempotency-Key: 3f0c2a8e-7b1d-4e55-9a10-1c2d3e4f5a6b

{ "accountId": 1, "amount": 100.00 }
```

```json
{
  "withdrawalId": "0b6f4c1e-2a3d-4f5e-8a9b-0c1d2e3f4a5b",
  "accountId": 1,
  "amount": 100.00,
  "status": "Completed",
  "rejectionReason": null,
  "processedAt": "2026-11-29T10:15:00.123+00:00"
}
```

**Example – rejected (422)**

```json
{
  "type": "https://tools.ietf.org/html/rfc4918#section-11.2",
  "title": "Withdrawal rejected",
  "status": 422,
  "detail": "The amount exceeds the per-transaction limit.",
  "reason": "ExceedsPerTransactionLimit",
  "withdrawalId": "5f7a351b-a749-4564-a8ab-6c098e41e99b"
}
```

**Example – validation error (400)**

```json
{
  "title": "One or more validation errors occurred.",
  "status": 400,
  "errors": { "Amount": ["amount cannot have more than 2 decimal places."] }
}
```

#### Business rules (`WithdrawalPolicy`)

Checked in this order; the first failure becomes the `reason`:

| `reason` | Rule | Default |
|---|---|---|
| `AccountNotActive` | Account status must be `ACTIVE` (not `FROZEN`, `DORMANT`, `CLOSED`) | – |
| `ExceedsPerTransactionLimit` | `amount ≤ MaxPerTransaction` | 50 000.00 |
| `ExceedsDailyLimit` | Completed withdrawals today + `amount` ≤ `DailyLimit`. "Today" is the business day in `Africa/Johannesburg` | 100 000.00 |
| `InsufficientFunds` | `balance ≥ amount` (no overdraft) | – |

Rejected attempts are still stored in the `withdrawals` table (audit trail) and can be fetched by id.

### 2.2 `GET /api/bank/withdrawals/{id}`

`id` must be a GUID (the `withdrawalId` returned by POST, or the `withdrawalId` in a 422 body). A value that is not a GUID does not match the route and returns 404.

| Status | Body |
|---|---|
| `200 OK` | `WithdrawalResponse` |
| `404 Not Found` | ProblemDetails, title `Withdrawal not found` |

```http
GET /api/bank/withdrawals/5F7A351B-A749-4564-A8AB-6C098E41E99B
```

```json
{
  "withdrawalId": "5f7a351b-a749-4564-a8ab-6c098e41e99b",
  "accountId": 4,
  "amount": 50000.01,
  "status": "Rejected",
  "rejectionReason": "ExceedsPerTransactionLimit",
  "processedAt": "2026-11-28T22:05:55.107+00:00"
}
```

### 2.3 `WithdrawalResponse`

| Field | Type | Notes |
|---|---|---|
| `withdrawalId` | GUID | Id of this attempt |
| `accountId` | integer | |
| `amount` | number | |
| `status` | string | `Completed` or `Rejected` |
| `rejectionReason` | string / null | One of the reasons above when `Rejected` |
| `processedAt` | ISO 8601 (UTC) | |

---

## 3. What happens on a withdrawal

```
POST /api/bank/withdraw
  │
  ├─ [ApiController] model validation  ── fails → 400
  │
  └─ WithdrawalService — one SQL transaction ─────────────────────────────┐
       1. Idempotency-Key seen before?   → same request: return it (200)   │
                                           different request: 409          │
       2. SELECT account WITH (UPDLOCK)  → missing → 404                   │
       3. Sum today's completed withdrawals for the account                │
       4. WithdrawalPolicy.Evaluate      → rejected → audit row → 422      │
       5. Debit + audit row + outbox row → COMMIT → 201                    │
  ────────────────────────────────────────────────────────────────────────┘

OutboxRelay (background, every ~1 s)
  reads unsent outbox rows → publishes to SNS → marks them sent
  on failure: records last_error, backs off exponentially (max 5 min), retries
```

Why it is built this way:

- **Row lock + transaction:** two concurrent withdrawals on the same account cannot both pass the funds check. A `CHECK (balance >= 0)` constraint is the final safety net.
- **Idempotency key:** a client that times out and retries is not debited twice.
- **Transactional outbox:** the event is saved in the same transaction as the debit, so there is never a debit without an event, or an event for a rolled-back debit.

### Event published to SNS

Topic from `Withdrawals:Events:TopicArn`. Delivery is at-least-once, so consumers de-duplicate on `eventId`.

```json
{
  "eventId": "9d2e...",
  "eventType": "bank.withdrawal.completed",
  "schemaVersion": 1,
  "occurredAt": "2026-11-29T10:15:00.123+00:00",
  "withdrawalId": "0b6f4c1e-...",
  "accountId": 1,
  "amount": "100.00",
  "status": "SUCCESSFUL"
}
```

`amount` is a string so its exact decimal value is kept.

---

## 4. Database tables

Created by `db/V1__withdrawal_schema.sql` (on top of an existing `accounts (id, balance)` table).

| Table | Purpose | Key columns |
|---|---|---|
| `accounts` | Balances | `id`, `balance` (≥ 0), `status` (`ACTIVE`/`FROZEN`/`DORMANT`/`CLOSED`) |
| `withdrawals` | One row per attempt: audit trail, idempotency store, daily-limit source | `id`, `idempotency_key` (unique), `account_id`, `amount`, `status`, `rejection_reason`, `balance_after`, `created_at` (UTC) |
| `outbox` | Events waiting to go to SNS | `event_id`, `event_type`, `payload`, `published_at` (NULL = not yet sent), `attempts`, `last_error` |
