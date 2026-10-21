
/*
SELECT * FROM [audit].[LogTextBuffer]
SELECT * FROM [audit].[LogText]
COMMIT
[audit].[load_LogText]
*/
CREATE      PROCEDURE [audit].[load_LogText]
  @SessionId         bigint         = NULL,
  @BufferHistoryMode tinyint        = 0,   -- 0 - Do not delete the buffering history.
                                           -- 1 - Delete the buffering history.
                                           -- 2 - Keep the buffering history for 1 days.
                                           -- 3 - Keep the buffering history for a days from setup.
  @RowCount          int            = NULL OUTPUT,
  @BufferId          bigint         = NULL OUTPUT,
  @ErrorMessage      varchar(4000)  = NULL OUTPUT,
  @Debug             bit            = 0
AS
BEGIN

SET CONCAT_NULL_YIELDS_NULL ON
SET NOCOUNT ON
DECLARE @LogID int, @ProcedureName varchar(510), @ProcedureParams varchar(max), @ProcedureInfo varchar(max), @AuditEnable nvarchar(256)
SET @AuditEnable = [dbo].[fn_GetSettingValue]('FullAuditEnabled')
SET @ProcedureName = '[' + OBJECT_SCHEMA_NAME(@@PROCID)+'].['+OBJECT_NAME(@@PROCID)+']'
IF @AuditEnable IS NOT NULL
BEGIN
  IF OBJECT_ID('tempdb..#LogProc') IS NULL
     SELECT * INTO #LogProc FROM [audit].[Template_LogProc]()

  SET @ProcedureParams =
    '@SessionId=' + ISNULL(LTRIM(STR(@SessionId, 30)),'NULL') + ', ' +
    '@BufferHistoryMode=' + ISNULL(LTRIM(STR(@BufferHistoryMode, 30)),'NULL') + ', ' +
    '@BufferId=' + ISNULL(LTRIM(STR(@BufferId, 30)),'NULL')
END
SET XACT_ABORT OFF


SET TRANSACTION ISOLATION LEVEL SNAPSHOT
--SNAPSHOT работает в 2 раза быстрее
--SET TRANSACTION ISOLATION LEVEL READ COMMITTED
--SET DEADLOCK_PRIORITY LOW
DECLARE @MinDate datetime2(4) = DATEFROMPARTS(1900, 01, 01),
    @UpdateDate datetime2(4)  = GetDate(),
    @BufferHistoryDays int

IF @BufferHistoryMode = 2
  SET @BufferHistoryDays = 1
ELSE
  SET @BufferHistoryDays = dbo.fn_GetBufferingDays(@ProcedureName)

CREATE TABLE #LockedList (
    [BufferId] bigint Primary key,
    [MessageId] uniqueidentifier,
    [MessageTypeId] tinyint
)

BEGIN TRY

    IF @AuditEnable IS NOT NULL
        EXEC [audit].[sp_LogStart] @AuditEnable = @AuditEnable, @ProcedureName = @ProcedureName, @ProcedureParams = @ProcedureParams, @LogID = @LogID OUTPUT

    IF ISNULL(@BufferId, 0) = 0
      INSERT INTO #LockedList
      SELECT TOP 200000 [BufferId], [MessageId], [MessageTypeId]
      FROM [audit].[LogTextBuffer] b
      WHERE b.[UpdatedAt] = @MinDate
      ORDER BY [BufferId]
    ELSE
      INSERT INTO #LockedList
      SELECT TOP 200000 [BufferId], [MessageId], [MessageTypeId]
      FROM [audit].[LogTextBuffer] b
      WHERE [BufferId] >= @BufferId
        AND b.[UpdatedAt] = @MinDate
      ORDER BY [BufferId]

    SET @RowCount = @@ROWCOUNT;
    IF @Debug = 1 BEGIN
      SELECT [@RowCount] = @RowCount, [@BufferId] = @BufferId
      SELECT '#LockedList', * FROM #LockedList
    END
    IF @RowCount = 0
    BEGIN

        EXEC [audit].[sp_LogFinish] @LogID = @LogID, @RowCount = 0, @ProcedureInfo = 'Empty buffer'
        RETURN 0
    END
    
    BEGIN TRANSACTION

    INSERT [audit].[LogText](
        [ObjectId],
        [KeyField],
        [KeyValue],
        [MessageCode],
        [Message],
        [TransactionCount],
        [DateCreate],
        [SysDbName],
        [SysUserName],
        [SysHostName],
        [SysAppName],
        [SPID]
    )
    SELECT
        [ObjectId]         = TRY_CAST(ObjectId AS int),
        [KeyField]         = NULLIF([KeyField],'NULL'),
        -- Перевод строки в bigint, с защитой от NULL (если нужно, можно тоже обернуть в ISNULL)
        [KeyValue]         = TRY_CAST(NULLIF([KeyValue],'NULL') AS bigint), 
        [MessageCode]      = NULLIF([MessageCode],'NULL'),
        [Message]          = NULLIF([Message],'NULL'),
        [TransactionCount] = TRY_CAST([TransactionCount] AS int),
        
        -- Заполнение NOT NULL полей на случай, если в JSON пришел NULL или текст 'NULL'
        [DateCreate]       = ISNULL(TRY_CAST([DateCreate] AS datetime2(4)), GetDate()),
        [SysDbName]        = ISNULL(NULLIF([SysDbName],'NULL'), DB_NAME()),
        [SysUserName]      = ISNULL(NULLIF([SysUserName],'NULL'), ORIGINAL_LOGIN()),
        [SysHostName]      = ISNULL(NULLIF([SysHostName],'NULL'), HOST_NAME()),
        [SysAppName]       = ISNULL(NULLIF([SysAppName],'NULL'), APP_NAME()),
        [SPID]             = ISNULL(TRY_CAST([SPID] AS int), 0)
    FROM [audit].[LogTextBuffer] b
    OUTER APPLY OPENJSON(b.MessageBody,'$')
    WITH
    (
        [ObjectId]     varchar(50)   '$[0]',
        [KeyField]     varchar(128)  '$[1]',
        [KeyValue]     varchar(128)  '$[2]',
        [MessageCode]  varchar(50)   '$[3]',
        [Message]      varchar(50)   '$[4]',
        [TransactionCount] varchar(max)  '$[5]',
        [DateCreate]   datetime2(4)  '$[6]',
        [SysDbName]    varchar(128)  '$[7]',
        [SysUserName]  varchar(256)  '$[8]',
        [SysHostName]  varchar(128)  '$[9]',
        [SysAppName]   varchar(128)  '$[10]',
        [SPID]         varchar(50)   '$[11]'
    ) M

    SET @BufferId = (SELECT MAX([BufferId]) FROM #LockedList)
    IF @Debug = 1 BEGIN
        SELECT
          [ObjectId]         = TRY_CAST(ObjectId AS int),
          [KeyField]         = NULLIF([KeyField],'NULL'),
          -- Перевод строки в bigint, с защитой от NULL (если нужно, можно тоже обернуть в ISNULL)
          [KeyValue]         = TRY_CAST(NULLIF([KeyValue],'NULL') AS bigint), 
          [MessageCode]      = NULLIF([MessageCode],'NULL'),
          [Message]          = NULLIF([Message],'NULL'),
          [TransactionCount] = TRY_CAST([TransactionCount] AS int),
        
          -- Заполнение NOT NULL полей на случай, если в JSON пришел NULL или текст 'NULL'
          [DateCreate]       = ISNULL(TRY_CAST([DateCreate] AS datetime2(4)), GetDate()),
          [SysDbName]        = ISNULL(NULLIF([SysDbName],'NULL'), DB_NAME()),
          [SysUserName]      = ISNULL(NULLIF([SysUserName],'NULL'), ORIGINAL_LOGIN()),
          [SysHostName]      = ISNULL(NULLIF([SysHostName],'NULL'), HOST_NAME()),
          [SysAppName]       = ISNULL(NULLIF([SysAppName],'NULL'), APP_NAME()),
          [SPID]             = ISNULL(TRY_CAST([SPID] AS int), 0)
        FROM [audit].[LogTextBuffer] b
        OUTER APPLY OPENJSON(b.MessageBody,'$')
        WITH
        (
            [ObjectId]     varchar(50)   '$[0]',
            [KeyField]     varchar(128)  '$[1]',
            [KeyValue]     varchar(128)  '$[2]',
            [MessageCode]  varchar(50)   '$[3]',
            [Message]      varchar(max)   '$[4]',
            [TransactionCount] varchar(50)  '$[5]',
            [DateCreate]   datetime2(4)  '$[6]',
            [SysDbName]    varchar(128)  '$[7]',
            [SysUserName]  varchar(256)  '$[8]',
            [SysHostName]  varchar(128)  '$[9]',
            [SysAppName]   varchar(128)  '$[10]',
            [SPID]         varchar(50)   '$[11]'
        ) M

        SELECT [@BufferId] = @BufferId
    END

    -- Update buffer table
    UPDATE b SET
        [UpdatedAt] = @UpdateDate
    FROM [audit].[LogTextBuffer] AS b
    INNER JOIN #LockedList l ON l.[BufferId] = b.[BufferId]

  COMMIT TRANSACTION

  EXEC [audit].[sp_LogFinish] @LogID = @LogID, @RowCount = @RowCount

  IF @BufferHistoryMode = 1 AND NOT EXISTS (SELECT 1 FROM [audit].[LogTextBuffer] WHERE [IsError] = 1)
  BEGIN
      DELETE b
      FROM [audit].[LogTextBuffer] b
      INNER JOIN #LockedList t ON b.[BufferId] = t.[BufferId]
  END

  IF @BufferHistoryMode >= 2 AND NOT EXISTS (SELECT 1 FROM [audit].[LogTextBuffer] WHERE [IsError] = 1)
    DELETE b
    FROM [audit].[LogTextBuffer] b
    WHERE DATEDIFF(DD, @UpdateDate, [UpdatedAt]) > @BufferHistoryDays

END TRY
BEGIN CATCH
  SET @ErrorMessage = ERROR_MESSAGE()
  IF XACT_STATE() <> 0 AND @@TRANCOUNT > 0
    ROLLBACK TRANSACTION

  DECLARE @err_session_id bigint;
  SET @err_session_id = ISNULL(@SessionId, 0)
  INSERT [mq].[SessionLog] ([SessionId], [SessionStateId], [ErrorMessage])
  SELECT
    [SessionId] = @err_session_id,
    [SessionStateId] = 3,
    [ErrorMessage] = 'Table [audit].[LogTextBuffer]. Error: ' + @ErrorMessage

  UPDATE b SET
    [SessionId] = @err_session_id,
    [IsError]   = 1,
    [UpdatedAt]  = ISNULL(@UpdateDate, GetDate())
  FROM [audit].[LogTextBuffer] b
  INNER JOIN #LockedList l ON b.[BufferId] = l.[BufferId]
  WHERE [IsError] = 0

  EXEC [audit].[sp_LogFinish] @LogID = @LogID, @RowCount = @RowCount, @ErrorMessage = @ErrorMessage
  EXEC [audit].[sp_Print] @StrPrint = @ErrorMessage
  RETURN -1
END CATCH

END