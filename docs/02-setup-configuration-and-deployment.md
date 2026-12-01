# BankMicroServiceSolution – Setup, Configuration and Deployment

How to configure, run and test `BankWithdrawalAPI` locally and against Amazon RDS for SQL Server. The solution does not use Docker; the API runs directly with `dotnet run` or from Visual Studio.
For the folder layout and endpoint reference see [01-folder-structure-and-api.md](01-folder-structure-and-api.md).

---

## 1. Prerequisites

| Tool | Used for |
|---|---|
| .NET 10 SDK | Build and run the API |
| Visual Studio 2022+/2026 (optional) | Open `BankMicroServiceSolution.slnx`, run/debug with the **http** profile |
| SQL Server (local) or Amazon RDS for SQL Server | Database |
| `sqlcmd` | Running the SQL scripts |
| AWS CLI + an AWS profile | SNS topic / SQS queue for events, RDS |
| Git Bash | Running `tests/smoke-test.sh` |

---

## 2. Configuration

All settings are in `BankWithdrawalAPI/appsettings.json`, overridden by `appsettings.Development.json`, user secrets and environment variables (later wins). Option sections are validated at startup, so a bad value stops the app immediately instead of failing on the first request.

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStrings:Bank` | `Server=localhost;Database=Bank;Integrated Security=true;TrustServerCertificate=true` | SQL Server connection. **Override this for RDS.** |
| `AWS:Region` | `af-south-1` (Development: `us-east-1`) | Region for the SNS client |
| `AWS:Profile` | Development: `bank-test` | Named profile in `~/.aws/credentials` |
| `Withdrawals:Limits:MaxPerTransaction` | `50000.00` | Per-withdrawal limit |
| `Withdrawals:Limits:DailyLimit` | `100000.00` | Per-account daily limit |
| `Withdrawals:Limits:BusinessTimeZone` | `Africa/Johannesburg` | Defines "today" for the daily limit |
| `Withdrawals:Events:TopicArn` | placeholder | SNS topic that receives withdrawal events |
| `Withdrawals:Events:FifoTopic` | `false` | `true` for a FIFO topic (ordered per account) |
| `Withdrawals:Outbox:PollInterval` | `00:00:01` | How often the relay checks for unsent events |
| `Withdrawals:Outbox:BatchSize` | `50` | Events per relay cycle (1–500) |
| `Withdrawals:Outbox:MaxRetryDelay` | `00:05:00` | Backoff ceiling while SNS publishing keeps failing |

Environment-variable form uses `__` for `:` — e.g. `ConnectionStrings__Bank`, `Withdrawals__Events__TopicArn`.

### Secrets

Do not commit passwords. The project has a `UserSecretsId`, so store them as user secrets (loaded automatically in Development):

```powershell
cd BankWithdrawalAPI
dotnet user-secrets set "ConnectionStrings:Bank" "Server=<rds-endpoint>,1433;Database=Bank;User Id=<user>;Password=<password>;Encrypt=true"
```

(or right-click the project in Visual Studio → **Manage User Secrets**). They are stored outside the project folder, in `%APPDATA%\Microsoft\UserSecrets\<UserSecretsId>\secrets.json`.

---

## 3. Run locally (SQL Server on this machine)

### 3.1 Create the database (once)

From the `BankMicroServiceSolution` folder:

```powershell
sqlcmd -S localhost -E -C -I -i db/local/V0__local_accounts_and_seed.sql   # creates DB "Bank" + accounts table
sqlcmd -S localhost -E -C -I -d Bank -i db/V1__withdrawal_schema.sql        # withdrawals, outbox, constraints
sqlcmd -S localhost -E -C -I -i db/local/seed.sql                           # 4 test accounts
```

`-E` = Windows login, `-C` = trust the local self-signed certificate, `-I` = `QUOTED_IDENTIFIER ON` (needed for the filtered index on `outbox`).

If the `Bank` database already exists from `solution-dotnet`, skip the first two commands — both solutions can share it.

### 3.2 Start the API

```powershell
cd BankWithdrawalAPI
dotnet run --launch-profile http        # http://localhost:5080
```

or press F5 in Visual Studio with the **http** / **https** profile. Check: `http://localhost:5080/health` → `Healthy`.

The startup log must show **both** of these lines:

```
Now listening on: http://localhost:5080
Hosting environment: Development
```

If it says port **5000** and/or `Production`, the launch profile was not used. Then `appsettings.Development.json` is not loaded, so the app uses region `af-south-1` and the `[default]` AWS credentials, and every SNS publish fails with *"The security token included in the request is invalid"* (withdrawals still work, events stay in `outbox`).

**Visual Studio checklist** (all three are needed):

1. Open the solution with **File → Open → Project/Solution** → `BankMicroServiceSolution.slnx`. Do **not** use File → Open → Folder: in folder mode Visual Studio runs the `.exe` directly and ignores `launchSettings.json`.
2. Right-click **BankWithdrawalAPI** → **Set as Startup Project**.
3. Choose **http** in the dropdown next to the green start button.

**Debugging (F5) vs running (Ctrl+F5):** with the debugger attached, Visual Studio pauses on `IdempotencyConflictException` (smoke test 3) and `AccountNotFoundException` (test 8). These are expected – `DomainExceptionHandler` turns them into 409 and 404 – but while paused, **the whole app freezes** and the smoke test hangs. Either run with **Ctrl+F5**, or in the exception popup untick **"Break when this exception type is user-unhandled"** for those two types and press Continue.

Only run **one** copy of the API. A second copy fails with *"address already in use"* on 5080; a copy on another port still runs its own outbox relay against the same database.

### 3.3 Test

Unit tests need no database or AWS. Run them from the solution folder, or from **Test Explorer** in Visual Studio:

```bash
dotnet test BankMicroServiceSolution.slnx
```

`dotnet build` also runs the SonarQube C# rules and the .NET analyzers, and any issue fails the build (`Directory.Build.props`). If the build fails with an `Sxxxx` or `CAxxxx` error, fix the code rather than suppressing the rule.

`BankWithdrawalAPI/BankWithdrawalAPI.http` has ready-made requests. For the full suite, reset the data then run the smoke test with **Git Bash**:

```bash
sqlcmd -S localhost -E -C -I -i db/local/seed.sql
bash tests/smoke-test.sh http://localhost:5080
```

**Make sure `bash` is Git Bash, not WSL.** In some terminals (e.g. Visual Studio's Developer Command Prompt) `bash` starts Linux bash inside WSL2, where `localhost` is the Linux VM, not Windows – every test then fails with `got 000` although the API is running. Check with `bash -c "uname -s"`: `Linux` = WSL, `MINGW64_NT…`/`MSYS_NT…` = Git Bash. To be safe, call Git Bash by its full path:

```
"C:\Program Files\Git\bin\bash.exe" tests/smoke-test.sh http://localhost:5080          (cmd)
& "C:\Program Files\Git\bin\bash.exe" tests/smoke-test.sh http://localhost:5080        (PowerShell)
```

**Purging the SQS test queue before a run:** `aws sqs purge-queue` can take up to 60 seconds, and messages that arrive meanwhile may be deleted too. Wait a minute after purging before running the test, or the queue can look empty.

`seed.sql` **deletes all rows** in `outbox`, `withdrawals` and `accounts`. Only run it against a local test database, never RDS production.

Test accounts after seeding:

| Account | Balance | Status | Exercises |
|---|---|---|---|
| 1 | 10 000.00 | ACTIVE | Success, idempotent replay |
| 2 | 100.00 | ACTIVE | `InsufficientFunds` |
| 3 | 5 000.00 | FROZEN | `AccountNotActive` |
| 4 | 500 000.00 | ACTIVE | Per-transaction and daily limits |

---

## 4. Docker (removed)

Docker support (Dockerfile, docker-compose project) was removed from this solution. Running in a Linux container needed SQL Server with TCP/IP and SQL-login authentication, while the local SQL Server is set up for Windows authentication only. The API now always runs directly on the machine (§3.2).

If containers are needed later (e.g. for ECS Fargate): add a Dockerfile back (Visual Studio: right-click the project → **Add → Docker Support**), use a SQL-login connection string (RDS endpoint, never `localhost`), and supply AWS credentials through the task's IAM role rather than a mounted `~/.aws`.

---

## 5. Amazon RDS for SQL Server

### 5.1 Create the instance

1. RDS console → **Create database** → **Microsoft SQL Server** (Express or Standard edition is enough for testing).
2. Set a master username and password (store them in Secrets Manager or user secrets, not in appsettings).
3. **Connectivity:** for testing from your PC set **Public access = Yes**; in production keep it private in the same VPC as the service.
4. **Security group:** allow inbound TCP **1433** from your IP (testing) or from the service's security group (production).
5. Wait until status is **Available**, then copy the **Endpoint** (e.g. `bank-db.xxxxxxxx.af-south-1.rds.amazonaws.com`).

### 5.2 Create the schema

RDS does not create a database for SQL Server automatically, and the app expects an existing `accounts` table.

```powershell
$ep = "bank-db.xxxxxxxx.af-south-1.rds.amazonaws.com"
sqlcmd -S "$ep,1433" -U <user> -P <password> -I -Q "CREATE DATABASE Bank"
sqlcmd -S "$ep,1433" -U <user> -P <password> -I -d Bank -Q "CREATE TABLE accounts (id BIGINT NOT NULL CONSTRAINT pk_accounts PRIMARY KEY, balance DECIMAL(19,2) NOT NULL)"
sqlcmd -S "$ep,1433" -U <user> -P <password> -I -d Bank -i db/V1__withdrawal_schema.sql
```

Skip the `CREATE TABLE accounts` line if you are migrating an existing accounts table. For a test instance you can then load test accounts with `db/local/seed.sql` (it deletes existing data).

### 5.3 Point the app at RDS

```powershell
cd BankWithdrawalAPI
dotnet user-secrets set "ConnectionStrings:Bank" "Server=$ep,1433;Database=Bank;User Id=<app-user>;Password=<password>;Encrypt=true;TrustServerCertificate=false"
```

Notes:

- `Encrypt=true` with `TrustServerCertificate=false` validates the RDS certificate. If your machine does not trust the RDS CA, install the [RDS CA bundle](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/UsingWithRDS.SSL.html) rather than switching to `TrustServerCertificate=true`.
- Create a dedicated login for the app with only `SELECT/INSERT/UPDATE` on `accounts`, `withdrawals` and `outbox`; keep the master user for administration.
- In AWS (ECS/EKS/App Runner) pass the connection string as an environment variable sourced from **Secrets Manager**, not baked into the image.

Verify: `GET /health` returns `Healthy`, then `POST /api/bank/withdraw` for an existing account returns 201.

---

### 5.4 Create the RDS instance with the AWS CLI (alternative to the console)

Run in **Git Bash** from the `BankMicroServiceSolution` folder, after setting up credentials (§6.1). This creates a small, publicly reachable **SQL Server Express** test instance in the default VPC, open on port 1433 to your current IP only. For production use a private subnet and no public access.

**Permissions first.** The IAM user needs `AmazonRDSFullAccess` and `AmazonEC2FullAccess` (attach them in IAM → Users → *user* → Add permissions, signed in as an admin). Without them every command fails with *"… is not authorized to perform: rds:DescribeDBInstances"* – and the RDS console simply shows nothing.

```bash
export AWS_PROFILE=bank-test AWS_REGION=us-east-1

# 1. Security group in the default VPC, allowing 1433 from your IP only (re-usable if it already exists)
vpc=$(aws ec2 describe-vpcs --filters Name=isDefault,Values=true --query 'Vpcs[0].VpcId' --output text)
sg=$(aws ec2 describe-security-groups --filters Name=group-name,Values=bank-db-sg Name=vpc-id,Values=$vpc \
      --query 'SecurityGroups[0].GroupId' --output text)
[ "$sg" = "None" ] && sg=$(aws ec2 create-security-group --group-name bank-db-sg \
      --description "Bank DB 1433 from my IP" --vpc-id "$vpc" --query GroupId --output text)
myip=$(curl -s https://checkip.amazonaws.com | tr -d '\r\n')
aws ec2 authorize-security-group-ingress --group-id "$sg" --protocol tcp --port 1433 --cidr "$myip/32"

# 2. Master password: generate a random one (letters + digits; RDS SQL Server forbids / @ " and space)
#    – nothing to type or remember; it ends up in user secrets in step 5.
DBPASS="$(LC_ALL=C tr -dc 'A-Za-z0-9' </dev/urandom | head -c 24)Aa1"
#    (or choose your own:  read -s -p "Master password (8+ chars): " DBPASS; echo)

# 3. The instance (Express edition, licence included, smallest class; takes ~10-20 minutes)
aws rds create-db-instance \
  --db-instance-identifier bank-db \
  --engine sqlserver-ex --license-model license-included \
  --db-instance-class db.t3.micro --allocated-storage 20 --storage-type gp2 \
  --master-username bankadmin --master-user-password "$DBPASS" \
  --vpc-security-group-ids "$sg" --publicly-accessible \
  --backup-retention-period 1 --no-multi-az --no-deletion-protection \
  --tags Key=project,Value=bank-withdrawal
# 'wait' gives up after 30 minutes; just run it again if it times out
aws rds wait db-instance-available --db-instance-identifier bank-db

# 4. Endpoint
ep=$(aws rds describe-db-instances --db-instance-identifier bank-db \
      --query 'DBInstances[0].Endpoint.Address' --output text)
echo "$ep"

# 5. Database + schema (sqlcmd from Git Bash; -I is required for the filtered index)
sqlcmd -S "$ep,1433" -U bankadmin -P "$DBPASS" -C -I -Q "CREATE DATABASE Bank"
sqlcmd -S "$ep,1433" -U bankadmin -P "$DBPASS" -C -I -d Bank \
  -Q "CREATE TABLE accounts (id BIGINT NOT NULL CONSTRAINT pk_accounts PRIMARY KEY, balance DECIMAL(19,2) NOT NULL)"
sqlcmd -S "$ep,1433" -U bankadmin -P "$DBPASS" -C -I -d Bank -i db/V1__withdrawal_schema.sql
sqlcmd -S "$ep,1433" -U bankadmin -P "$DBPASS" -C -I -i db/local/seed.sql      # TEST instance only: wipes data

# 6. Point the app at it (stored in user secrets, not in the repo), then restart the API
dotnet user-secrets set --project BankWithdrawalAPI "ConnectionStrings:Bank" \
  "Server=$ep,1433;Database=Bank;User Id=bankadmin;Password=$DBPASS;Encrypt=true;TrustServerCertificate=true"
```

**Where the password lives afterwards:** only in user secrets – `%APPDATA%\Microsoft\UserSecrets\<UserSecretsId>\secrets.json` (Visual Studio: right-click the project → **Manage User Secrets**). Forgot it? Reset it with `aws rds modify-db-instance --db-instance-identifier bank-db --master-user-password <new> --apply-immediately` and update the secret.

**Switch between RDS and the local database:** the user secret overrides `appsettings.json`.

```bash
dotnet user-secrets list   --project BankWithdrawalAPI                          # shows what is set
dotnet user-secrets remove --project BankWithdrawalAPI "ConnectionStrings:Bank" # back to local SQL Server
```

Restart the API after either change. To confirm which database the app is using, make a withdrawal and look for the row on that server.

`-C` / `TrustServerCertificate=true` skip certificate validation, which is acceptable only for a quick test. For anything else install the RDS CA bundle and use `TrustServerCertificate=false` (§5.3), and use a dedicated app login instead of `bankadmin`.

If your IP changes (home internet often does), re-run the `authorize-security-group-ingress` line with the new IP.

**Pause or remove it** (RDS charges per hour while running, outside the free tier):

```bash
aws rds stop-db-instance --db-instance-identifier bank-db          # pause (auto-starts again after 7 days)
aws rds start-db-instance --db-instance-identifier bank-db
aws rds delete-db-instance --db-instance-identifier bank-db --skip-final-snapshot --delete-automated-backups
aws rds wait db-instance-deleted --db-instance-identifier bank-db
aws ec2 delete-security-group --group-id "$sg"
```

---

## 6. AWS: credentials, SNS and SQS

All commands below are for **Git Bash** (they use `$(...)` and `export`). Testing uses `us-east-1`; `af-south-1` is an opt-in region that is disabled on new AWS accounts.

### 6.1 Credentials (AWS CLI profile)

Use an IAM user, never the root account. For this project it needs `AmazonSNSFullAccess` and `AmazonSQSFullAccess` (plus `AmazonRDSFullAccess` and `AmazonEC2FullAccess` only if you create RDS from the CLI, §5.4).

```bash
aws --version                                   # AWS CLI v2 installed?
aws configure --profile bank-test               # paste access key ID + secret, region us-east-1, output json
aws sts get-caller-identity --profile bank-test # must print your account ID and user ARN
```

The app picks the profile up from `appsettings.Development.json` (`AWS:Profile` = `bank-test`, `AWS:Region` = `us-east-1`) – **only when it runs in Development** (§3.2). The AWS client reads the profile once at startup, so restart the API after `aws configure`.

**Replace an invalid or deactivated key** (error *"The security token included in the request is invalid"* in `outbox.last_error`):

1. IAM console → **Users** → your user → **Security credentials** → **Create access key** (or set the old one back to *Active*).
2. `aws configure --profile bank-test` and enter the new key.
3. `aws sts get-caller-identity --profile bank-test` to confirm.
4. Leave the API running: the outbox relay retries on its own (backoff up to 5 minutes) and the stuck events are sent.

Check which identity / keys the profile uses:

```bash
aws configure list --profile bank-test
aws iam list-access-keys --profile bank-test --query 'AccessKeyMetadata[].[AccessKeyId,Status]' --output table
```

### 6.2 Create the SNS topic and a test SQS queue (one-time)

```bash
export AWS_PROFILE=bank-test AWS_REGION=us-east-1

topic=$(aws sns create-topic --name withdrawal-events --query TopicArn --output text)
qurl=$(aws sqs create-queue --queue-name withdrawal-events-test --query QueueUrl --output text)
qarn=$(aws sqs get-queue-attributes --queue-url "$qurl" --attribute-names QueueArn --query Attributes.QueueArn --output text)

# Queue policy: allow ONLY this topic to send to the queue
cat > qattr.json <<EOF
{"Policy": "{\"Version\":\"2012-10-17\",\"Statement\":[{\"Effect\":\"Allow\",\"Principal\":{\"Service\":\"sns.amazonaws.com\"},\"Action\":\"sqs:SendMessage\",\"Resource\":\"$qarn\",\"Condition\":{\"ArnEquals\":{\"aws:SourceArn\":\"$topic\"}}}]}"}
EOF
aws sqs set-queue-attributes --queue-url "$qurl" --attributes file://qattr.json && rm qattr.json

# Subscribe the queue; raw delivery = the queue receives the event JSON as-is
aws sns subscribe --topic-arn "$topic" --protocol sqs --notification-endpoint "$qarn" \
  --attributes RawMessageDelivery=true

echo "TopicArn: $topic"
```

Put the printed ARN in `BankWithdrawalAPI/appsettings.Development.json` → `Withdrawals:Events:TopicArn` (or `dotnet user-secrets set --project BankWithdrawalAPI "Withdrawals:Events:TopicArn" "$topic"`). The identity the app runs as needs `sns:Publish` on that topic.

Verify the setup:

```bash
aws sns list-topics --query 'Topics[].TopicArn' --output table
aws sns list-subscriptions-by-topic --topic-arn "$topic" --query 'Subscriptions[].[Protocol,Endpoint]' --output table
# Send a test message by hand and read it back
aws sns publish --topic-arn "$topic" --message '{"test":true}'
aws sqs receive-message --queue-url "$qurl" --wait-time-seconds 5 --query 'Messages[].Body'
```

### 6.3 Check that withdrawal events arrived

Each completed withdrawal produces one event about 1 second after the debit commits.

```bash
export AWS_PROFILE=bank-test AWS_REGION=us-east-1
qurl=$(aws sqs get-queue-url --queue-name withdrawal-events-test --query QueueUrl --output text)

aws sqs receive-message --queue-url "$qurl" --max-number-of-messages 10 --wait-time-seconds 5 \
  --message-attribute-names All --query 'Messages[].Body'
aws sqs get-queue-attributes --queue-url "$qurl" \
  --attribute-names ApproximateNumberOfMessages ApproximateNumberOfMessagesNotVisible
aws sqs purge-queue --queue-url "$qurl"            # empty the queue after a test run
```

Messages you read but don't delete reappear after the visibility timeout (30 s): that is SQS's at-least-once delivery.

And the outbox side:

```sql
SELECT id, attempts, published_at, last_error FROM outbox ORDER BY id;
```

`published_at` set = sent. `published_at` NULL with `last_error` = SNS failed; the relay is backing off and retries automatically once the cause is fixed (credentials, topic ARN, region, permissions).

### 6.4 Clean up

```bash
export AWS_PROFILE=bank-test AWS_REGION=us-east-1
aws sns delete-topic --topic-arn "$(aws sns list-topics --query "Topics[?ends_with(TopicArn,':withdrawal-events')].TopicArn" --output text)"
aws sqs delete-queue --queue-url "$(aws sqs get-queue-url --queue-name withdrawal-events-test --query QueueUrl --output text)"
```

Then deactivate the IAM user's access key (IAM → Users → Security credentials). Delete the RDS instance as in §5.4 if you created one.

### 6.5 AWS command quick reference

| Task | Command |
|---|---|
| Who am I? | `aws sts get-caller-identity --profile bank-test` |
| Set / replace keys | `aws configure --profile bank-test` |
| List topics | `aws sns list-topics` |
| Topic subscriptions | `aws sns list-subscriptions-by-topic --topic-arn <arn>` |
| Publish a test message | `aws sns publish --topic-arn <arn> --message '{"test":true}'` |
| Queue URL | `aws sqs get-queue-url --queue-name withdrawal-events-test` |
| Read messages | `aws sqs receive-message --queue-url <url> --max-number-of-messages 10 --wait-time-seconds 5` |
| Queue depth | `aws sqs get-queue-attributes --queue-url <url> --attribute-names ApproximateNumberOfMessages` |
| Empty queue | `aws sqs purge-queue --queue-url <url>` |
| RDS status / endpoint | `aws rds describe-db-instances --db-instance-identifier bank-db --query 'DBInstances[0].[DBInstanceStatus,Endpoint.Address]'` |
| Stop / start RDS | `aws rds stop-db-instance` / `aws rds start-db-instance --db-instance-identifier bank-db` |
| Allow a new IP to RDS | `aws ec2 authorize-security-group-ingress --group-id <sg> --protocol tcp --port 1433 --cidr <ip>/32` |

---

## 7. Observability

| What | Where |
|---|---|
| Health | `GET /health` |
| Logs | Console (structured); each request, each publish/failure from `OutboxRelay` |
| Metrics / traces | OpenTelemetry over OTLP (`UseOtlpExporter`), meter `Bank.Withdrawals` — counts of processed withdrawals by outcome, idempotent replays, events published and publish failures. Point `OTEL_EXPORTER_OTLP_ENDPOINT` at an ADOT collector to ship them to CloudWatch / X-Ray. |
| OpenAPI | `GET /openapi/v1.json` (Development only) |

---

## 8. Troubleshooting

| Symptom | Likely cause | Fix |
|---|---|---|
| 404 on `/api/bank/{id}` or `/bank/...` | Wrong route | Use `/api/bank/withdraw` and `/api/bank/withdrawals/{guid}` |
| App exits at startup with an options validation error | Missing/invalid config value (e.g. empty `TopicArn`) | Fix the key named in the error |
| `Connection string 'Bank' is missing` | No `ConnectionStrings:Bank` | Set it in appsettings, user secrets or env |
| SQL timeout / network error to RDS | Security group, public access, or wrong endpoint/port | Allow 1433 from your IP; use `endpoint,1433` |
| Worked yesterday, RDS connection times out today | Your public IP changed; the security group only allows the old one | `curl https://checkip.amazonaws.com`, then add it with `authorize-security-group-ingress` (§5.4) |
| RDS console shows no databases | Wrong region (must be **US East (N. Virginia)**), wrong account, or the instance was never created | Check region/account in the console header; `aws rds describe-db-instances` |
| `not authorized to perform: rds:…` / `ec2:…` | IAM user lacks RDS/EC2 permissions | Attach `AmazonRDSFullAccess` + `AmazonEC2FullAccess` (§5.4) |
| Smoke test: every result `got 000`, API is running | `bash` is WSL, not Git Bash (or wrong port) | `"C:\Program Files\Git\bin\bash.exe" tests/smoke-test.sh …` (§3.3) |
| SQS queue empty right after a test run | Purged less than 60 s before the run, or console in the wrong region | Wait 60 s after purging; console region `us-east-1` |
| `The certificate chain was issued by an authority that is not trusted` | RDS CA not trusted locally | Install the RDS CA bundle |
| API listens on **5000** / log says `Production` | Started without a launch profile (Visual Studio in Open Folder mode, or the `.exe` run directly) | Open the `.slnx`, use the **http** profile, or `dotnet run --launch-profile http` (§3.2) |
| `last_error`: *security token is invalid* although `aws sts get-caller-identity --profile bank-test` works | App not in Development (uses `af-south-1` + `[default]`), or started before the key was changed | Fix the launch profile; restart the API |
| `Failed to bind to address http://127.0.0.1:5080: address already in use` | Another copy of the API is running | Stop it (Ctrl+C / Shift+F5), or find it: `Get-Process -Id (Get-NetTCPConnection -State Listen -LocalPort 5080).OwningProcess` |
| `CREATE INDEX failed ... QUOTED_IDENTIFIER` | `sqlcmd` run without `-I` | Re-run with `-I` |
| Outbox rows stay unpublished | AWS credentials/region/topic wrong, or no `sns:Publish` permission | Check `last_error` in `outbox` |
| `last_error`: *The security token included in the request is invalid* | Access key in the `bank-test` profile deactivated/deleted or mistyped | New key + `aws configure --profile bank-test` (§6.1) |
| `last_error`: *Topic does not exist* / *NotFound* | `TopicArn` wrong account/region, or topic deleted | `aws sns list-topics`, fix `Withdrawals:Events:TopicArn` |
| Smoke test shows `000` for every request | Nothing listening on the URL you passed | Use the port in the API's `Now listening on:` log line, e.g. `bash tests/smoke-test.sh http://localhost:5000` |
| Smoke test hangs after test 2 | Visual Studio debugger paused on the expected `IdempotencyConflictException` | Run with Ctrl+F5, or press Continue |
