# Bank Account Withdrawal Microservice

A .NET 10 ASP.NET Core Web API that debits a bank account only when the balance covers the amount, then publishes a withdrawal event. It uses SQL Server through Dapper (local, or Amazon RDS) and Amazon SNS with SQS subscribers.

Main features:

- Concurrency-safe debit. The account row is locked inside a transaction, and a `CHECK (balance >= 0)` constraint backs it up.
- Transactional outbox, with a background relay to SNS that retries with exponential backoff.
- Idempotency through an `Idempotency-Key` header.
- Per-transaction and daily withdrawal limits, using the SAST business day.
- RFC 9457 ProblemDetails errors, an audit table, structured logs and OpenTelemetry metrics.

## Quick start

```powershell
# 1. Create the database and schema (local SQL Server)
sqlcmd -S localhost -E -C -I -i db/local/V0__local_accounts_and_seed.sql
sqlcmd -S localhost -E -C -I -d Bank -i db/V1__withdrawal_schema.sql
sqlcmd -S localhost -E -C -I -i db/local/seed.sql

# 2. Run the API (http://localhost:5080)
dotnet run --project BankWithdrawalAPI

# 3. Unit tests
dotnet test

# 4. Smoke test against the running API (Git Bash)
bash tests/smoke-test.sh http://localhost:5080
```

## Code quality

Every build runs the SonarQube C# rules (`SonarAnalyzer.CSharp`) and the .NET `latest-recommended` analyzers, with warnings treated as errors (see `Directory.Build.props`). A rule violation fails the build, so the code stays clean for SonarQube and SonarQube for IDE.

See the setup guide for AWS (SNS/SQS) and Amazon RDS configuration.

## Documentation

| Document | Contents |
|---|---|
| [docs/README.md](docs/README.md) | Approach, request flow, validation, design choices, AWS services, assumptions, testing, change log |
| [docs/01-folder-structure-and-api.md](docs/01-folder-structure-and-api.md) | Folder and file guide, full API reference with examples |
| [docs/02-setup-configuration-and-deployment.md](docs/02-setup-configuration-and-deployment.md) | Configuration, running locally, Amazon RDS and AWS CLI setup, troubleshooting |
| [docs/BankWithdrawalAPI-Solution-Design.pdf](docs/BankWithdrawalAPI-Solution-Design.pdf) | Solution design document |
| [docs/BankWithdrawalAPI-Solution-Architecture-Sanlam.pdf](docs/BankWithdrawalAPI-Solution-Architecture-Sanlam.pdf) | Solution architecture document |

## Layout

```
BankWithdrawalAPI/   Web API: Controllers, Domain, Persistence, Events (outbox + SNS), Options
db/                  SQL schema (V1) and local seed scripts
tests/               Unit tests (BankWithdrawalAPI.Tests) and smoke-test.sh (end-to-end checks)
docs/                Documentation and design/architecture PDFs
```
