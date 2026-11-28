-- Sample source data for local development (SAP ASE / Sybase).
-- Applied by local/docker-compose.yml via isql. Re-runnable.
use master
go
if not exists (select 1 from master..sysdatabases where name = 'tradedb')
    create database tradedb
go
use tradedb
go
if exists (select 1 from sysobjects where name = 'trades' and type = 'U')
    drop table trades
go
create table trades (
    trade_id      int            not null,
    symbol        varchar(16)    not null,
    quantity      int            not null,
    price         numeric(18, 4) not null,
    trade_date    datetime       not null,
    counterparty  varchar(64)    null,
    constraint pk_trades primary key (trade_id)
)
go
insert into trades values (1, 'AAPL', 100, 189.1200, '2026-11-27 09:30:00', 'ACME BANK')
insert into trades values (2, 'MSFT',  50, 412.5000, '2026-11-27 09:31:15', 'ACME BANK')
insert into trades values (3, 'AMZN',  25, 201.0001, '2026-11-27 10:02:00', null)
insert into trades values (4, 'GOOG',  10, 175.3300, '2026-11-27 11:45:30', 'GLOBEX')
insert into trades values (5, 'AAPL', 200, 189.0000, '2026-11-27 15:59:59', 'INITECH')
go
