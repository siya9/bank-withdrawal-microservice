-- SQL Server (2019+ / Amazon RDS for SQL Server).
-- Assumes the existing table: accounts (id BIGINT PK, balance DECIMAL).

-- Account lifecycle status: only ACTIVE accounts may be debited.
ALTER TABLE accounts ADD
    status VARCHAR(20) NOT NULL
        CONSTRAINT df_accounts_status DEFAULT 'ACTIVE'
        CONSTRAINT chk_accounts_status CHECK (status IN ('ACTIVE', 'FROZEN', 'DORMANT', 'CLOSED'));
GO

-- Defence in depth: the database itself refuses a negative balance, even if a
-- future code path forgets the funds check. Matches the original rule (no overdraft).
ALTER TABLE accounts
    ADD CONSTRAINT chk_accounts_balance_non_negative CHECK (balance >= 0);
GO

-- One row per withdrawal attempt, completed or rejected.
-- This is the audit trail, the idempotency store and the source for daily limits.
CREATE TABLE withdrawals (
    id                UNIQUEIDENTIFIER NOT NULL CONSTRAINT pk_withdrawals PRIMARY KEY NONCLUSTERED,
    idempotency_key   VARCHAR(64)      NOT NULL,
    account_id        BIGINT           NOT NULL CONSTRAINT fk_withdrawals_account REFERENCES accounts (id),
    amount            DECIMAL(19, 2)   NOT NULL CONSTRAINT chk_withdrawals_amount CHECK (amount > 0),
    status            VARCHAR(20)      NOT NULL CONSTRAINT chk_withdrawals_status CHECK (status IN ('COMPLETED', 'REJECTED')),
    rejection_reason  VARCHAR(40)      NULL,
    balance_after     DECIMAL(19, 2)   NULL,      -- set for COMPLETED; supports reconciliation
    created_at        DATETIME2(3)     NOT NULL,  -- always UTC
    CONSTRAINT uq_withdrawals_idempotency_key UNIQUE (idempotency_key),
    CONSTRAINT chk_withdrawals_reason CHECK (
        (status = 'COMPLETED' AND rejection_reason IS NULL AND balance_after IS NOT NULL) OR
        (status = 'REJECTED'  AND rejection_reason IS NOT NULL))
);

-- Clustered on (account, time): serves the daily-limit query and account history,
-- and avoids the page splits a random GUID clustered key would cause.
CREATE CLUSTERED INDEX cix_withdrawals_account_created ON withdrawals (account_id, created_at);
GO

-- Transactional outbox: written in the same transaction as the debit,
-- relayed to SNS afterwards by OutboxRelay.
CREATE TABLE outbox (
    id            BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT pk_outbox PRIMARY KEY,
    event_id      UNIQUEIDENTIFIER      NOT NULL CONSTRAINT uq_outbox_event_id UNIQUE,
    event_type    VARCHAR(100)          NOT NULL,
    aggregate_id  VARCHAR(64)           NOT NULL,
    payload       NVARCHAR(MAX)         NOT NULL,
    created_at    DATETIME2(3)          NOT NULL,
    published_at  DATETIME2(3)          NULL,
    attempts      INT                   NOT NULL CONSTRAINT df_outbox_attempts DEFAULT 0,
    last_error    NVARCHAR(1000)        NULL
);

-- Filtered index: keeps the relay's "what is left to send" query cheap as the table grows.
CREATE INDEX ix_outbox_unpublished ON outbox (id) WHERE published_at IS NULL;
GO
