-- LOCAL TESTING ONLY. Stands in for the pre-existing `accounts` table the
-- real migration (V1) assumes, then V1 is applied on top.
-- Run order: this file (creates DB + accounts) -> ../V1__withdrawal_schema.sql -> seed.sql

IF DB_ID('Bank') IS NULL
    CREATE DATABASE Bank;
GO

USE Bank;
GO

IF OBJECT_ID('accounts') IS NULL
    CREATE TABLE accounts (
        id      BIGINT         NOT NULL CONSTRAINT pk_accounts PRIMARY KEY,
        balance DECIMAL(19, 2) NOT NULL
    );
GO
