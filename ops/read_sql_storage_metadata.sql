SET NOCOUNT ON;

SELECT
    N'SQL_SERVER',
    CONVERT(nvarchar(128), SERVERPROPERTY('Edition')),
    CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')),
    CONVERT(varchar(33), SYSUTCDATETIME(), 126);

SELECT
    N'SQL_DB',
    name,
    recovery_model_desc,
    log_reuse_wait_desc
FROM sys.databases
WHERE name LIKE N'ClubReportHub[_]%'
ORDER BY name;

SELECT
    N'SQL_FILE',
    database_info.name,
    file_info.type_desc,
    file_info.file_id,
    CONVERT(bigint, file_info.size) * 8192,
    file_info.growth,
    file_info.is_percent_growth
FROM sys.databases AS database_info
JOIN sys.master_files AS file_info ON file_info.database_id = database_info.database_id
WHERE database_info.name LIKE N'ClubReportHub[_]%'
ORDER BY database_info.name, file_info.file_id;

SELECT
    N'SQL_LOG',
    database_info.name,
    CONVERT(decimal(18, 2), log_info.active_log_size_mb),
    CONVERT(decimal(18, 2), log_info.total_log_size_mb),
    CONVERT(decimal(18, 2), log_info.log_since_last_log_backup_mb),
    log_info.log_truncation_holdup_reason,
    CONVERT(varchar(33), log_info.log_backup_time, 126)
FROM sys.databases AS database_info
CROSS APPLY sys.dm_db_log_stats(database_info.database_id) AS log_info
WHERE database_info.name LIKE N'ClubReportHub[_]%'
    AND database_info.state_desc = N'ONLINE'
ORDER BY database_info.name;

SELECT TOP (30)
    N'SQL_ACTIVE_TX',
    database_info.name,
    session_info.session_id,
    DATEDIFF_BIG(second, log_tx.database_transaction_begin_time, SYSDATETIME())
FROM sys.dm_tran_database_transactions AS log_tx
JOIN sys.databases AS database_info ON database_info.database_id = log_tx.database_id
LEFT JOIN sys.dm_tran_session_transactions AS session_info
    ON session_info.transaction_id = log_tx.transaction_id
WHERE database_info.name LIKE N'ClubReportHub[_]%'
    AND log_tx.database_transaction_begin_time IS NOT NULL
    AND log_tx.database_transaction_state IN (3, 4, 5)
ORDER BY log_tx.database_transaction_begin_time, database_info.name, session_info.session_id;
GO
