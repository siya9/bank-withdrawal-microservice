# Bank Account Withdrawal – Microservice Solution (BankMicroServiceSolution)

**Stack:** C# / .NET 10 (ASP.NET Core Web API with controllers), Microsoft SQL Server (local, or Amazon RDS for SQL Server) via Dapper, Amazon SNS (events) with Amazon SQS subscribers.

**What this is:** the withdrawal service from `solution-dotnet`, repackaged in the layout of `DemoMicroServiceSolution` (one Web API project under a `/Microservices/` solution folder), with a controller instead of Minimal API endpoints, and set up to run against Amazon RDS. The business logic, SQL and events are unchanged. Docker support was added and later removed (see §10); the API runs directly on the machine.

**Status:** builds with 0 warnings / 0 errors under the SonarQube C# rules and the .NET recommended analyzers; 55 unit tests pass; the extended smoke test passes 22/22 (2026-12-01, see §9.6). Earlier (2026-11-29), end-to-end tested against a local SQL Server and real AWS SNS + SQS: all 18 smoke-test checks of that time passed, and every completed withdrawal's event arrived in SQS (see §9.6). Also tested against **Amazon RDS for SQL Server** (`bank-db`, `us-east-1`): 18/18 pass, data written to RDS, events delivered (see §6.2 and §9.6).

**Other docs in this folder:**
- [`01-folder-structure-and-api.md`](01-folder-structure-and-api.md) – every folder and file, and the full API reference with examples.
- [`02-setup-configuration-and-deployment.md`](02-setup-configuration-and-deployment.md) – configuration, running from Visual Studio / CLI, Amazon RDS and AWS CLI commands step by step, troubleshooting.

**Contents:** 1 Approach · 2 Request flow · 3 Validation · 4 Features · 5 Design choices · 6 AWS services and database (6.5 Dapper over EF Core) · 7 Library notes · 8 Assumptions · 9 Running and testing · 10 Change log

## 1. Approach

The business capability is: **debit an account only if the balance covers the amount, and publish a withdrawal event when it succeeds.** The event keeps the original fields (`amount` as a string, `accountId`, `status: "SUCCESSFUL"`) so existing event consumers keep working.

The fixes to the original Java code are the same as in `solution-dotnet`, correctness first, structure second:

| # | Problem in the original | Impact | Fix |
|---|---|---|---|
| 1 | Balance read and update are separate statements with no lock or transaction | Two concurrent withdrawals can both pass the check, so the account can be overdrawn | Lock the account row (`WITH (UPDLOCK, ROWLOCK)`) inside a transaction, plus a `CHECK (balance >= 0)` constraint as a final safety net |
| 2 | SNS publish code is after `return` in every branch | The event is never sent (in Java also a compile error: unreachable code) | Event written to a transactional outbox |
| 3 | Even if reachable, the DB update and SNS publish are not atomic | Money moves with no event, or an event is sent for a rolled-back debit | **Transactional outbox:** the event is saved in the same transaction as the debit and relayed to SNS afterwards |
| 4 | No idempotency | A client retry after a timeout debits twice | `Idempotency-Key` header, unique in the database |
| 5 | No input validation | Zero, negative or sub-cent amounts accepted | `[ApiController]` model validation + business rule policy |
| 6 | Unknown account throws `EmptyResultDataAccessException` (500) | Wrong status code, leaks internals | 404 ProblemDetails |
| 7 | Plain string responses, always HTTP 200 | Clients must parse text to know what happened | Proper status codes + RFC 9457 ProblemDetails |
| 8 | SNS client built in the controller; region and topic ARN hard-coded | Not testable, not configurable per environment | DI-registered client, validated options |
| 9 | Controller does everything | Hard to test and change | Thin controller → service → policy/repositories |
| 10 | No audit trail, logs or metrics | Can't answer "what happened to this withdrawal?" | `withdrawals` audit table, structured logs, OpenTelemetry |
| 11 | Hand-built JSON with no event ID, timestamp or version | Consumers can't de-duplicate or evolve | Typed event serialised with System.Text.Json |

## 2. Request flow

```
POST /api/bank/withdraw  (JSON body + Idempotency-Key header)
  │
  ├─ BankController: [ApiController] model validation  ── fails → 400
  │
  └─ WithdrawalService  ── one DB transaction ───────────────────────────────┐
       1. Key seen before?            → same request: stored result (200)    │
                                        different request: 409               │
       2. SELECT account WITH(UPDLOCK)→ missing → 404                        │
       3. Sum today's withdrawals (SAST business day)                        │
       4. WithdrawalPolicy.Evaluate   → rejected → audit row → 422           │
       5. Debit + audit row + outbox row → COMMIT → 201                      │
  ──────────────────────────────────────────────────────────────────────────┘
OutboxRelay (background) → reads unsent outbox rows → SNS → marks sent
                            └─ publish fails → waits longer each time (exponential backoff), then retries

SNS topic "withdrawal-events" → copies each event to every subscribed SQS queue → consumers
```

**Where the code lives.** `BankWithdrawalAPI/Controllers/BankController.cs` is an MVC API controller (`[Route("api/[controller]")]`, `[ApiController]`), the same pattern as `CustomerController` in the Demo solution. It has two actions:

| Action | Attribute | Route |
|---|---|---|
| `Withdraw` | `[HttpPost("withdraw")]` | `POST /api/bank/withdraw` |
| `GetWithdrawal` | `[HttpGet("withdrawals/{id:guid}")]` | `GET /api/bank/withdrawals/{id}` |

The controller only deals with HTTP: it builds a `WithdrawCommand`, calls `WithdrawalService`, and turns the result into a status code. Controllers are switched on in `Program.cs` with `AddControllers()` and `MapControllers()`.

| Folder (in `BankWithdrawalAPI/`) | Responsibility | Key files |
|---|---|---|
| `Controllers/` | HTTP routes and status codes | `BankController.cs` |
| `Api/` | Request/response contracts, error mapping | `Contracts.cs`, `DomainExceptionHandler.cs` |
| `Domain/` | Business rules and the withdrawal workflow | `WithdrawalPolicy.cs`, `WithdrawalService.cs`, `Model.cs` |
| `Persistence/` | SQL Server access with Dapper | `AccountRepository.cs`, `WithdrawalRepository.cs`, `OutboxRepository.cs`, `SqlConnectionFactory.cs` |
| `Events/` | Outbox relay, backoff, SNS publishing, metrics | `OutboxRelay.cs`, `OutboxBackoff.cs`, `SnsEventPublisher.cs`, `Events.cs`, `WithdrawalMetrics.cs` |
| `Options/` | Typed, validated configuration | `WithdrawalOptions.cs` |

Solution-level files (`.slnx`, `db/`, `tests/`) are described in [`01-folder-structure-and-api.md`](01-folder-structure-and-api.md).

## 3. Validation (two layers, on purpose)

| Layer | Where | What | Why there |
|---|---|---|---|
| **Input validation** | `WithdrawalRequest` + `[MoneyAmount]`, and `[Required, StringLength, RegularExpression]` on the header parameter (rules in `IdempotencyKey`); run automatically by `[ApiController]` | Fields present; `accountId > 0`; `amount > 0` with at most 2 decimals and within DECIMAL(19, 2); `Idempotency-Key` 8–64 chars from `A–Z a–z 0–9 . _ : -` (regex with a 100 ms timeout); valid JSON; `application/json` only (415); body ≤ 4 KB (413) | Cheap, needs no data, rejects bad requests before touching the database (400 `ValidationProblemDetails`) |
| **Business validation** | `WithdrawalPolicy` (pure static function) | Account active; per-transaction limit; daily limit; sufficient funds | Needs account data and must run **inside the lock**, otherwise the answer can be stale (422 with a `reason` code) |

`WithdrawalPolicy` has no database, clock or I/O, so every rule can be unit-tested with plain values. Rule order is deliberate: account status first (no point checking limits on a frozen account), funds last (the original rule).

## 4. Features

### Included
- **Idempotency.** Mobile and ATM networks retry on timeout, and in banking a retry must never become a second debit. The same key with the same request returns the original result (200); the same key with a different request returns 409.
- **Account status check.** Frozen, dormant or closed accounts cannot be debited (e.g. legal holds, deceased estates).
- **Per-transaction and daily limits.** Config-driven. The "day" is the bank's business day in `Africa/Johannesburg`, not UTC, which would otherwise reset at 02:00 local time.
- **Audit record for every attempt.** Completed and rejected attempts are stored with the reason and balance after, written once and never updated.
- **Withdrawal lookup** (`GET /api/bank/withdrawals/{id}`) so a client that lost the response can check the outcome.
- **Reliable events.** Transactional outbox, at-least-once delivery, `eventId` for consumer de-duplication, optional FIFO ordering per account.
- **OpenAPI document** at `/openapi/v1.json` in Development (`AddOpenApi()`); the controller declares every response type with `[ProducesResponseType]`.
- **Payment hardening.**
  - The debit `UPDATE` re-checks `balance >= @amount`, so a debit that the balance doesn't cover changes no row and fails. This is a second guard next to `chk_accounts_balance_non_negative`.
  - Once every write has succeeded, the commit runs with `CancellationToken.None`, so a client disconnect can't leave the outcome unclear.
  - Payment responses carry `Cache-Control: no-store`.
  - Every response carries `X-Content-Type-Options`, `X-Frame-Options`, `Content-Security-Policy` and `Referrer-Policy`. HSTS is sent outside Development, and the `Server` header is removed.
  - Startup fails if `MaxPerTransaction` is greater than `DailyLimit`.
- **Static analysis and unit tests.**
  - Every build runs the SonarQube C# rules (`SonarAnalyzer.CSharp`) and the .NET `latest-recommended` analyzers, with warnings treated as errors (`Directory.Build.props`).
  - 55 xUnit tests in `tests/BankWithdrawalAPI.Tests` cover the policy boundaries, input validation, backoff, the event contract and the SAST business day.

### Suggested next (deliberately not built)
- **Double-entry ledger** instead of mutating a single `balance` column.
- **Available vs ledger balance and holds** (card authorisations, uncleared deposits).
- **Overdraft facilities and fees** – would plug into `WithdrawalPolicy`.
- **Currency** – assumed single-currency (ZAR).
- **AML / fraud screening hook** before approving.
- **Reversals** – a compensating credit linked to the original withdrawal ID.
- **Customer notification** – another SQS subscriber to the SNS topic.
- **Per-account/product limits** stored in the database instead of global config.
- **Outbox dead-letter state** – mark messages past N failed attempts as dead and alert.
- **Authentication and authorisation.** For example, JWT bearer tokens from Cognito, with the caller allowed to debit only accounts it owns. Today anyone who can reach the API can debit any account. This is the most important gap before production.
- **Rate limiting** per client or account (ASP.NET Core `AddRateLimiter`).
- **Integration tests** for the SQL paths (for example, Testcontainers with SQL Server) and a CI pipeline that runs the build, the analyzers and the tests on every push.
- **A database health check** – `/health` currently reports the process only, not whether SQL Server/RDS is reachable.
- **Swagger UI or Scalar** on top of the existing OpenAPI document.

## 5. Key design choices and trade-offs

**Controller instead of Minimal APIs.** Matches the Demo solution's style and what most .NET teams expect to see. `[ApiController]` gives automatic model validation, 400 `ValidationProblemDetails` and ProblemDetails for error status codes without extra code. The controller stays thin; all logic is in `WithdrawalService` and `WithdrawalPolicy`, so swapping back to Minimal APIs would only touch the HTTP layer.

**Route `/api/bank/...`** comes from `[Route("api/[controller]")]` on `BankController`. It differs from `solution-dotnet` (`/bank/...`); the smoke test and `.http` file were updated to match.

**Pessimistic row lock (`WITH (UPDLOCK, ROWLOCK)`).** Once limits and status checks were added, a single conditional `UPDATE … WHERE balance >= @amount` was no longer enough, because the daily-limit check also needs a consistent view. Locking the account row serialises withdrawals *on the same account* only, for a few milliseconds; different accounts are unaffected. `UPDLOCK` rather than a shared lock avoids the deadlock two shared-then-update transactions would cause. Optimistic concurrency (version column + retry) suits low-contention data, but a busy account would see repeated retries.

**Transactional outbox instead of publishing directly.** Publishing to SNS inside the request means either the debit commits and the publish fails (lost event), or the publish succeeds and the commit fails (phantom event). The outbox makes the event part of the same commit.
- *Trade-off:* events arrive about 1 second later, and delivery is at-least-once, so consumers must de-duplicate on `eventId`.
- *Alternative:* change-data-capture (Debezium) avoids polling but adds infrastructure.

**Relay stops at the first failure in a batch.** This keeps events in order. If SNS is down, everything waits anyway; if one message is bad, `attempts` and `last_error` make it visible.

**Exponential backoff in the relay.** The AWS SDK retries a single `Publish` call on transient errors. When it gives up, `OutboxRelay` waits `PollInterval × 2^failures`, capped at `MaxRetryDelay` (default 5 minutes), with jitter. One successful cycle resets it to 1 s. Without this, an SNS outage made the relay retry every second (613 failed attempts on one message during testing of `solution-dotnet`).

**Dapper rather than EF Core.** The Demo solution uses EF Core; this one deliberately does not. The critical logic is a few precise SQL statements (lock hints, `OUTPUT inserted.balance`, `READPAST`), and Dapper keeps them explicit and reviewable. EF Core would add change tracking and generated SQL that would have to be worked around for the locking. The schema is managed by versioned SQL scripts (`db/`), not `EnsureCreated`/migrations. Full comparison, code from this project, and when EF Core would be the better choice: **§6.5**.

**Not built:** no CQRS, MediatR, generic repositories or ports-and-adapters layering. `IEventPublisher` is the one abstraction, because it isolates AWS and is what tests need to fake.

**Money.** `decimal` in C#, `DECIMAL(19,2)` in the database, a string in the event (JavaScript consumers would lose precision with a JSON number), formatted with the **invariant culture** (on an `en-ZA` server `100.50m.ToString()` gives `"100,50"`).

## 6. AWS services and database

### 6.1 SNS and SQS

**Amazon SNS** is publish/subscribe: the service publishes to a **topic**, and SNS copies each message to every **subscriber** (SQS queues, Lambda, HTTP, email…). SNS does not store messages.

**Amazon SQS** is a durable queue: messages stay (up to 14 days) until a consumer reads and **deletes** them. A message read but not deleted reappears after the visibility timeout, so delivery is at-least-once.

**Fan-out:** each consumer gets its own SQS queue subscribed to the one topic, so every consumer receives every event at its own pace.

```
BankWithdrawalAPI ──► outbox table ──► OutboxRelay ──► SNS topic "withdrawal-events"
                                                          ├──► SQS: notifications    ──► SMS/push service
                                                          ├──► SQS: fraud-monitoring ──► fraud service
                                                          └──► SQS: ledger/reporting ──► reconciliation
```

| What | Where | Detail |
|---|---|---|
| Publish | `Events/SnsEventPublisher.cs` | `PublishRequest` to `Withdrawals:Events:TopicArn`; body is the JSON event |
| `eventType` message attribute | `SnsEventPublisher` | Lets a queue use a **filter policy** without parsing the body |
| FIFO option | `Withdrawals:Events:FifoTopic` | `MessageGroupId` = account ID (per-account order), `MessageDeduplicationId` = `eventId` |
| Client | `Program.cs` | `AddAWSService<IAmazonSimpleNotificationService>()`: one shared, thread-safe client; region/credentials from the `AWS` section or the default credential chain |
| Never published during a request | `OutboxRelay` | An SNS outage can't lose events or fail withdrawals |

**Recommended per consumer queue:** raw message delivery, a dead-letter queue with `maxReceiveCount`, a queue policy restricted to this topic (`aws:SourceArn`), SSE-KMS encryption.

Event example:

```json
{"eventId":"c1ce8759-c12d-4fd9-823a-eda5efc41f04","eventType":"bank.withdrawal.completed","schemaVersion":1,
 "occurredAt":"2026-11-28T21:50:05.79+00:00","withdrawalId":"47476d05-b7fc-4bba-876a-2b243a006e63",
 "accountId":1,"amount":"7.25","status":"SUCCESSFUL"}
```

### 6.2 Amazon RDS for SQL Server

This solution is intended to run against **Amazon RDS for SQL Server**. Nothing in the code is RDS-specific; only the connection string changes (set in user secrets, which override `appsettings.json`; remove the secret to go back to the local database).

**Test instance created on 2026-11-29** (with the CLI commands in `02-…` §5.4):

| Setting | Value |
|---|---|
| Identifier / region | `bank-db`, US East (N. Virginia) `us-east-1` |
| Engine | SQL Server **Express** 2019 (`sqlserver-ex` 15.00.4500.2), licence included |
| Size | `db.t3.micro`, 20 GB gp2, single AZ, 1-day automated backups, no deletion protection |
| Network | Default VPC, publicly accessible, security group `bank-db-sg` allowing TCP 1433 **from one IP only** (the developer's) |
| Master login | `bankadmin`; random 27-character password, stored only in the project's user secrets |
| Tag | `project = bank-withdrawal` |
| Cost | Free tier (750 h/month for 12 months) if the account is eligible, otherwise roughly US$0.02–0.03/hour plus storage. Stop or delete it when not testing (`02-…` §5.4) |

This is a **test** setup. Production would use a private subnet (no public access), Multi-AZ, a dedicated least-privilege app login instead of the master user, certificate validation (`TrustServerCertificate=false`), the password in Secrets Manager, and deletion protection.

| Concern | Approach |
|---|---|
| Connection string | `ConnectionStrings:Bank`, with SQL authentication: `Server=<endpoint>,1433;Database=Bank;User Id=…;Password=…;Encrypt=true` |
| Where the secret lives | User secrets locally (`UserSecretsId` is set in the csproj); **AWS Secrets Manager** injected as an environment variable in AWS |
| Authentication | SQL login. Windows authentication (`Integrated Security`) is not available against RDS |
| Encryption in transit | `Encrypt=true`, `TrustServerCertificate=false`, with the RDS CA bundle trusted |
| Network | Port 1433 open only to the service's security group (or your IP while testing); no public access in production |
| Schema | Create database `Bank` and the `accounts` table, then run `db/V1__withdrawal_schema.sql`. RDS does not create the database for you |
| App login | A dedicated login with only `SELECT/INSERT/UPDATE` on `accounts`, `withdrawals`, `outbox`; the master user is for administration only |
| Resilience | Multi-AZ for automatic failover, automated backups and point-in-time restore |

Step-by-step commands are in [`02-setup-configuration-and-deployment.md`](02-setup-configuration-and-deployment.md) §5.

### 6.3 All services

| Service | Role |
|---|---|
| **Amazon RDS for SQL Server** | ACID transactions, row locks, exact `DECIMAL`, `READPAST`, backups, Multi-AZ |
| **Amazon SNS** | Publishes withdrawal events; FIFO optional |
| **Amazon SQS** | One queue per consumer, each with a dead-letter queue |
| **AWS Secrets Manager** | Database credentials |
| **Hosting (future)** | Elastic Beanstalk / EC2 run the app as-is; ECS Fargate would need a Dockerfile added back. Lambda is a poor fit for the long-running relay |
| **CloudWatch / X-Ray** | Logs, metrics and traces via OpenTelemetry (OTLP → ADOT collector) |
| **Region `af-south-1`** | Keeps customer financial data in South Africa (POPIA) |

**Why relational (summary – data access is covered in §6.5):** the debit, audit row and event must commit together, which is one ACID transaction. PostgreSQL on RDS/Aurora would be a cheaper alternative with the same design (`FOR UPDATE SKIP LOCKED` instead of `UPDLOCK, READPAST`).

**Schema notes:** money is `DECIMAL(19,2)`; times are `DATETIME2` in UTC; `withdrawals` is clustered on `(account_id, created_at)` rather than the GUID; the outbox has a filtered index on unsent rows.

### 6.4 Configuration reference

Settings are in `BankWithdrawalAPI/appsettings.json`, overridden by `appsettings.Development.json`, user secrets and environment variables (e.g. `ConnectionStrings__Bank`). Options are validated at startup.

| Setting | Default | Meaning |
|---|---|---|
| `ConnectionStrings:Bank` | local SQL Server, Windows auth | Database connection; set to RDS via secrets |
| `AWS:Region` / `AWS:Profile` | `af-south-1` / (none); Development `us-east-1` / `bank-test` | SNS region and local AWS profile. In AWS, leave `Profile` empty and use the task's IAM role |
| `Withdrawals:Limits:MaxPerTransaction` | 50 000.00 | Largest single withdrawal |
| `Withdrawals:Limits:DailyLimit` | 100 000.00 | Total completed withdrawals per account per business day |
| `Withdrawals:Limits:BusinessTimeZone` | `Africa/Johannesburg` | When the "day" starts |
| `Withdrawals:Events:TopicArn` | placeholder ARN | SNS topic |
| `Withdrawals:Events:FifoTopic` | `false` | FIFO ordering and de-duplication |
| `Withdrawals:Outbox:PollInterval` | `00:00:01` | Relay poll interval when healthy |
| `Withdrawals:Outbox:BatchSize` | 50 | Events per relay cycle (1–500) |
| `Withdrawals:Outbox:MaxRetryDelay` | `00:05:00` | Longest backoff wait (1 s – 1 h) |

### 6.5 Data access: Dapper over Entity Framework Core

**Decision:** the service uses **Dapper** (a micro-ORM) with hand-written SQL, not **Entity Framework Core** (a full ORM). `DemoMicroServiceSolution` uses EF Core, so this is a deliberate difference, not an oversight.

#### What each one is

| | Dapper | EF Core |
|---|---|---|
| Kind | Micro-ORM: extension methods on `DbConnection` (`QueryAsync<T>`, `ExecuteAsync`, `ExecuteScalarAsync<T>`) | Full ORM: `DbContext`, `DbSet<T>`, LINQ queries, change tracking |
| Who writes the SQL | You | EF generates it from LINQ |
| Mapping | Result columns → object properties (here SQL aliases map `balance_after` → `BalanceAfter`) | Entity model with keys, relationships, navigation properties |
| Schema | Your own scripts (`db/V1__withdrawal_schema.sql`) | Migrations, or `EnsureCreated()` as in the Demo's `CustomerDbContext` |
| Transactions | Explicit `DbTransaction` passed to each call | `SaveChanges()` is transactional; explicit `BeginTransaction()` for more |
| Overhead | Very low – close to raw ADO.NET | Higher (change tracker, query translation), much improved in recent versions |
| Owner | Open source, originally built by Stack Overflow for their own site | Microsoft, official .NET data-access stack |

#### Why Dapper fits this service

The correctness of a withdrawal depends on **exactly which SQL runs and which locks it takes**. With Dapper that SQL is in the repository code, where a reviewer can see it:

**1. Pessimistic row lock** – `Persistence/AccountRepository.cs`. Concurrent withdrawals on the same account queue on this lock, so the funds and limit checks can't be beaten by a race:

```csharp
var row = await tx.Connection!.QuerySingleOrDefaultAsync<AccountRow>(new CommandDefinition(
    "SELECT id, balance, status FROM accounts WITH (UPDLOCK, ROWLOCK) WHERE id = @accountId",
    new { accountId }, tx, cancellationToken: ct));
```

**2. Debit and read the new balance in one statement** – `OUTPUT inserted.balance` returns the balance after the update, without a second query:

```csharp
tx.Connection!.ExecuteScalarAsync<decimal>(new CommandDefinition(
    "UPDATE accounts SET balance = balance - @amount OUTPUT inserted.balance WHERE id = @accountId",
    new { accountId, amount }, tx, cancellationToken: ct));
```

**3. Outbox claiming that is safe with several app instances** – `Persistence/OutboxRepository.cs`. `READPAST` skips rows another instance has locked (SQL Server's equivalent of PostgreSQL's `FOR UPDATE SKIP LOCKED`):

```sql
SELECT TOP (@batchSize) id AS Id, event_id AS EventId, ...
  FROM outbox WITH (UPDLOCK, READPAST, ROWLOCK)
 WHERE published_at IS NULL
 ORDER BY id
```

**4. One transaction across three repositories** – `Domain/WithdrawalService.cs` opens one connection and one transaction, and passes the same `tx` to `AccountRepository`, `WithdrawalRepository` and `OutboxRepository`. The debit, the audit row and the outbox event commit or roll back together – that is what makes the transactional outbox work:

```csharp
await using var conn = await connections.OpenAsync(ct);
await using var tx = await conn.BeginTransactionAsync(ct);
var account = await accounts.GetForUpdateAsync(cmd.AccountId, tx, ct) ?? throw ...;
...
var balanceAfter = await accounts.DebitAsync(cmd.AccountId, cmd.Amount, tx, ct);
await withdrawals.InsertAsync(withdrawal, tx, ct);
await outbox.AppendAsync(WithdrawalCompletedEvent.From(withdrawal), tx, ct);
await tx.CommitAsync(ct);
```

**Other reasons:**
- **Nothing to track.** Every row is written once (audit records are never updated) or changed by one targeted `UPDATE`. EF's change tracker would add cost and give nothing back.
- **Parameterised by default.** Values go in as anonymous objects (`new { accountId, amount }`), never concatenated into SQL, so there is no SQL-injection risk.
- **Schema owned by scripts.** The bank's `accounts` table already exists (the migration only alters it) and is likely used by other systems; reviewed, versioned SQL scripts fit that better than EF migrations or `EnsureCreated()` (which the Demo calls from the `DbContext` constructor – fine for a demo, not for a production database).
- **Small dependency.** One package (`Dapper`) on top of `Microsoft.Data.SqlClient`.

#### What the same lock would look like in EF Core

EF Core *can* do it, but only by dropping back to raw SQL for the critical parts:

```csharp
await using var tx = await db.Database.BeginTransactionAsync(ct);
var account = await db.Accounts
    .FromSql($"SELECT * FROM accounts WITH (UPDLOCK, ROWLOCK) WHERE id = {accountId}")
    .SingleOrDefaultAsync(ct);
// ... rules ...
account.Balance -= amount;               // tracked change, written by SaveChanges
db.Withdrawals.Add(withdrawal);
db.Outbox.Add(outboxMessage);
await db.SaveChangesAsync(ct);
await tx.CommitAsync(ct);
```

So the locking SQL is still hand-written; EF adds a model, a change tracker and generated `UPDATE`/`INSERT` statements around it. The alternative without lock hints is optimistic concurrency (a `rowversion` column + retry on `DbUpdateConcurrencyException`), which works but makes a busy account retry repeatedly.

#### Trade-offs of choosing Dapper

| Cost | How it's handled here |
|---|---|
| More SQL to write and maintain | Only ~10 statements, each in a small repository method with a comment explaining it |
| No compile-time checking of SQL | The smoke test (22 checks) exercises every statement against a real database (local SQL Server and RDS) |
| Manual mapping for some types | Small private row records (e.g. `AccountRow`) convert DB strings to enums |
| No migrations tooling | Versioned scripts in `db/` (Flyway-style names `V1__…`) |
| Tied to SQL Server syntax (`UPDLOCK`, `READPAST`, `OUTPUT`) | Accepted: moving to PostgreSQL means rewriting ~10 statements (`FOR UPDATE SKIP LOCKED`, `RETURNING`), not the design |

#### When EF Core would be the better choice

- CRUD-heavy features with many entities and relationships (customer profiles, product catalogue, admin screens) – like the Demo's `CustomerController`.
- Teams that want LINQ, migrations and less hand-written SQL.
- A realistic mix in a bank: **EF Core for general CRUD, Dapper (or EF's `FromSql`/`ExecuteSql`) for money-movement and reporting paths** where the exact SQL and locking must be visible. Both can share the same database and even the same connection.

## 7. Library usage notes

- **`[ApiController]`** validates DataAnnotations on the body and on `[FromHeader]` parameters automatically and returns 400 `ValidationProblemDetails`, including for malformed JSON. (In `solution-dotnet` the same job is done by .NET 10's Minimal API `AddValidation()`.)
- **`ProblemDetailsFactory`** builds the 422 body, so it gets the same `type`/`traceId` shape as framework errors; `reason` and `withdrawalId` are added as extensions.
- **`CreatedAtAction(nameof(GetWithdrawal), …)`** generates the `Location` header from the GET route, so it can't drift from the real URL.
- **`DomainExceptionHandler`** (`IExceptionHandler`) maps `AccountNotFoundException` → 404 and `IdempotencyConflictException` → 409 for controllers and middleware alike.
- **`AddOpenApi()` / `MapOpenApi()`** (`Microsoft.AspNetCore.OpenApi`) – built-in OpenAPI document; mapped in Development only.
- **`<RootNamespace>Bank.Withdrawals</RootNamespace>`** keeps the original namespaces while the project/assembly is called `BankWithdrawalAPI`, so files can be compared one-to-one with `solution-dotnet`.
- **Dapper:** every `SELECT` aliases its `snake_case` columns to PascalCase (`balance_after AS BalanceAfter`), in the same order as the row record's constructor, so Dapper maps by constructor. No global `MatchNamesWithUnderscores` setting is needed.
- **Logging:** `Events/Log.cs` uses `[LoggerMessage]` source generation. There's no per-call parsing or boxing, and each message has a stable `EventId` (1000–1103) that alerts can match on. Balances and request bodies are never logged.
- **Repository interfaces** (`IAccountRepository`, `IWithdrawalRepository`, `IOutboxRepository`) are registered in DI, so `WithdrawalService` and `OutboxRelay` can be tested with fakes.
- **`Microsoft.Data.SqlClient`** (not the legacy `System.Data.SqlClient`) is the supported SQL Server driver, and the one that supports RDS TLS settings (`Encrypt`, `TrustServerCertificate`). Connections are pooled per connection string.
- A duplicate idempotency key surfaces as `SqlException` 2627 (unique constraint) or 2601 (unique index).
- SQL Server lock hints: `UPDLOCK` holds an update lock to the end of the transaction; `READPAST` skips rows locked by others; `ROWLOCK` asks for row-level locks.
- `TimeProvider` replaces `DateTime.UtcNow`, so tests can control the clock.
- `AddAWSService<IAmazonSimpleNotificationService>()` registers one shared client; AWS SDK v4 collection properties such as `MessageAttributes` default to `null`, so they are initialised explicitly.
- `TreatWarningsAsErrors` also turns NuGet vulnerability warnings (NU1901/NU1902) into build errors – deliberate for banking code.
- **`SonarAnalyzer.CSharp`** is referenced in `Directory.Build.props` for every project. SonarQube, SonarQube for IDE and the build therefore report the same C# issues, and any issue fails the build.

## 8. Assumptions

- Single currency (ZAR); no overdraft.
- `accounts` already exists in production; the migration adds `status` and a non-negative check.
- Limit values in `appsettings.json` are illustrative.
- Authentication and account ownership are out of scope per the brief.
- Runs directly on Windows (no container); local SQL Server uses Windows authentication.

## 9. Running and testing

Full detail (prerequisites, Visual Studio checklist, RDS, SNS/SQS setup, troubleshooting) is in [`02-setup-configuration-and-deployment.md`](02-setup-configuration-and-deployment.md). The short version:

### 9.1 Open the solution

Open `BankMicroServiceSolution/BankMicroServiceSolution.slnx` in Visual Studio, or use the CLI from the `BankMicroServiceSolution` folder:

```powershell
dotnet build BankMicroServiceSolution.slnx
```

### 9.2 Database

Local SQL Server (same scripts as `solution-dotnet`; skip if the `Bank` database already exists):

```powershell
sqlcmd -S localhost -E -C -I -i db/local/V0__local_accounts_and_seed.sql
sqlcmd -S localhost -E -C -I -d Bank -i db/V1__withdrawal_schema.sql
sqlcmd -S localhost -E -C -I -i db/local/seed.sql
```

RDS: create the `Bank` database and `accounts` table, run `db/V1__withdrawal_schema.sql`, then:

```powershell
cd BankWithdrawalAPI
dotnet user-secrets set "ConnectionStrings:Bank" "Server=<rds-endpoint>,1433;Database=Bank;User Id=<user>;Password=<password>;Encrypt=true"
```

### 9.3 Run the API

| How | Command / action | URL |
|---|---|---|
| CLI | `cd BankWithdrawalAPI` then `dotnet run --launch-profile http` | `http://localhost:5080` |
| Visual Studio | Open the **`.slnx`** (not the folder), startup project **BankWithdrawalAPI**, profile **http**; Ctrl+F5 to run, F5 to debug | `http://localhost:5080` |

The log must say `Now listening on: http://localhost:5080` **and** `Hosting environment: Development`. Port 5000 / `Production` means the launch profile wasn't used, and SNS publishing will fail (see `02-…` §3.2). When debugging with F5, Visual Studio pauses on the expected exceptions in smoke tests 3 and 8; untick "Break when this exception type is user-unhandled" for them, or use Ctrl+F5.

### 9.4 Test

Quick requests: `BankWithdrawalAPI/BankWithdrawalAPI.http`.

Unit tests (no database or AWS needed):

```bash
dotnet test BankMicroServiceSolution.slnx
```

Full smoke test (Git Bash; **`seed.sql` deletes all data – local test databases only**):

```bash
sqlcmd -S localhost -E -C -I -i db/local/seed.sql
bash tests/smoke-test.sh http://localhost:5080
```

| # | Scenario | Expected |
|---|---|---|
| 1 | Normal withdrawal | 201 Created |
| 2 | Same request + same `Idempotency-Key` | 200, original result, no second debit |
| 3 | Same key, different amount | 409 Conflict |
| 4–6 | Insufficient funds / frozen account / over per-transaction limit | 422 with `reason` |
| 7a–c | Two 50 000 withdrawals, then 0.01 more the same day | 201, 201, 422 `ExceedsDailyLimit` |
| 8 | Unknown account | 404 |
| 9–13b | Negative amount, 3 decimals, missing amount, missing header, short key, malformed JSON | 400 |
| 13c–d | Unsafe characters in the key; amount above DECIMAL(19, 2) | 400 |
| 13e | `Content-Type: text/plain` | 415 |
| 13f | Payment response headers | `Cache-Control` contains `no-store` |
| 14–15 | `GET /api/bank/withdrawals/{id}` existing / unknown | 200 / 404 |

Test accounts after seeding: 1 (10 000, ACTIVE), 2 (100, ACTIVE), 3 (5 000, FROZEN), 4 (500 000, ACTIVE).

### 9.5 Events

With an SNS topic and subscribed SQS queue set up (see `02-…` §6), each successful withdrawal produces one event about 1 s later. Check the outbox:

```sql
SELECT id, attempts, published_at, last_error FROM outbox ORDER BY id;
```

### 9.6 Results of the last test runs (2026-11-29)

| Check | Result |
|---|---|
| `dotnet build BankMicroServiceSolution.slnx` | Succeeded, 0 warnings, 0 errors (also after removing Docker) |
| `tests/smoke-test.sh` – API via `dotnet run --launch-profile http` (5080, Development) | **18 / 18 passed** |
| `tests/smoke-test.sh` – Visual Studio debug session | **18 / 18 passed** (after unticking break-on-exception for tests 3 and 8) |
| Balances after a run | Account 1: 10 000 → 9 899.50 (idempotent retry not charged twice); account 4: 500 000 → 400 000; accounts 2, 3 unchanged |
| `withdrawals` table | 7 rows: 3 `COMPLETED`, 4 `REJECTED` (`InsufficientFunds`, `AccountNotActive`, `ExceedsPerTransactionLimit`, `ExceedsDailyLimit`) |
| Events (Development mode) | 3 outbox rows published to SNS on the **first attempt**, 1.8–2.3 s after the debit; exactly 3 distinct events received in SQS `withdrawal-events-test` with `eventType = bank.withdrawal.completed` |
| Events when started without the launch profile (Production) | Withdrawals still succeed; events stay in `outbox` with *"The security token included in the request is invalid"* (region `af-south-1` + `[default]` credentials). Sent once the API runs in Development |
| `tests/smoke-test.sh` – API against **Amazon RDS** (`bank-db`, connection string from user secrets) | **18 / 18 passed**. RDS balances afterwards: account 1 = 9 899.50, account 4 = 400 000.00; 7 rows in `withdrawals`; 3 outbox events published on the first attempt and received in SQS. The local database was not touched (its last write predates the RDS run) |
| RDS setup | `Bank` database, `accounts` table, `V1__withdrawal_schema.sql` and seed applied with `sqlcmd` over TLS; SQL Server 2019 (15.0.4500.2) |
| **2026-12-01**, after the SonarQube and payment-hardening changes: `dotnet build` | 0 warnings, 0 errors with `SonarAnalyzer.CSharp` and `AnalysisLevel=latest-recommended` |
| **2026-12-01**: `dotnet test` | **55 / 55 passed** |
| **2026-12-01**: `tests/smoke-test.sh` against local SQL Server (Production mode) | **22 / 22 passed**. Account 1 = 9 899.50; 7 rows in `withdrawals` (3 `COMPLETED`, 4 `REJECTED`); 3 outbox events. The events stayed unsent on purpose: the placeholder topic ARN was used, and the relay backed off 1 s → 2 s → 5 s → 9 s |
| Pitfalls found while testing | Smoke test run through WSL `bash` → every check `000` (use Git Bash); IAM user had no RDS/EC2 permissions (added); see `02-…` §8 |

## 10. Change log (compared with `solution-dotnet`)

| Change | Files | Why |
|---|---|---|
| New solution in the Demo's layout | `BankMicroServiceSolution.slnx` | Same structure as `DemoMicroServiceSolution` |
| Project renamed `BankWithdrawalAPI`, namespaces kept | `BankWithdrawalAPI.csproj` (`RootNamespace`, `UserSecretsId`, OpenAPI package) | Match the Demo naming; keep code comparable with the original |
| Minimal API endpoints replaced by a controller | `Controllers/BankController.cs` (new), `Api/WithdrawalEndpoints.cs` (removed), `Program.cs` | Controller-based Web API, as in the Demo |
| Routes moved under `/api` | `BankController.cs`, `tests/smoke-test.sh`, `BankWithdrawalAPI.http` | `[Route("api/[controller]")]` convention |
| Validation via `[ApiController]` | `Program.cs` (`AddControllers` instead of `AddValidation`), `Api/Contracts.cs` comment | Minimal API validation does not apply to controllers |
| OpenAPI document | `Program.cs`, csproj | As in the Demo |
| Launch profiles | `Properties/launchSettings.json` | http 5080 / https 7080, both Development |
| **Docker removed** (added first, to match the Demo) | Deleted `docker-compose.dcproj`, `docker-compose.yml`, `docker-compose.override.yml`, solution-level `launchSettings.json`, `.dockerignore`, `BankWithdrawalAPI/Dockerfile`; removed the Docker properties and `Microsoft.VisualStudio.Azure.Containers.Tools.Targets` from the csproj, the docker-compose entry from the `.slnx` and the "Container (Dockerfile)" launch profile | In the container the API could not reach the local SQL Server (Windows authentication only, TCP/IP disabled), and Visual Studio started docker-compose on F5 by default |
| Amazon RDS test instance | AWS only (no code change): `bank-db`, security group `bank-db-sg`; connection string in user secrets | Run the service against managed SQL Server instead of the local one |
| Documentation | `BankMicroServiceSolutionDocs/README.md`, `01-folder-structure-and-api.md`, `02-setup-configuration-and-deployment.md` | This folder |
| SonarQube rules enforced in the build | `Directory.Build.props` (new), csproj | Same C# rules as SonarQube; any issue fails the build |
| Analyzer fixes | `DomainExceptionHandler.cs`, `Contracts.cs` (parameter names), `Program.cs` (`await RunAsync`), `Events/Log.cs` (new, `[LoggerMessage]`), repositories (interfaces; constructor-mapped row records) | Fix all 25 issues the analyzers reported |
| Payment hardening | `Contracts.cs`, `BankController.cs`, `AccountRepository.cs`, `WithdrawalService.cs`, `Program.cs` | Amount ceiling, key character set, 4 KB / JSON-only body, `no-store`, guarded debit, non-cancellable commit, security headers, limits sanity check (§4) |
| Unit tests | `tests/BankWithdrawalAPI.Tests` (new), `.slnx` | 55 tests for the pure business logic |
| Smoke test extended | `tests/smoke-test.sh` | 18 → 22 checks |
