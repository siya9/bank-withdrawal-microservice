-- LOCAL TESTING ONLY. Resets test data to a known state; safe to re-run.
USE Bank;
GO

DELETE FROM outbox;
DELETE FROM withdrawals;
DELETE FROM accounts;

INSERT INTO accounts (id, balance, status) VALUES
    (1,  10000.00, 'ACTIVE'),   -- happy path
    (2,    100.00, 'ACTIVE'),   -- insufficient funds
    (3,   5000.00, 'FROZEN'),   -- account not active
    (4, 500000.00, 'ACTIVE');   -- per-transaction / daily limits (50k / 100k)
GO
