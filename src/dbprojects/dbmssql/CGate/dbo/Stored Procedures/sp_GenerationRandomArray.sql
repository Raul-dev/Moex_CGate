--SELECT  RAND()
/*TRUNCATE TABLE  [crs].[OrdersLogBuffer]
TRUNCATE TABLE [mq].[MessageQueue] 
SELECT * FROM [crs].[OrdersLogBuffer]
SELECT * FROM [mq].[MessageQueue]
EXEC sp_GenerationRandomArray 'crs','OrdersLog'
SELECT * FROM [dbo].[DataGeneration]
TRUNCATE TABLE [mq].[MessageQueue]
[["55","42","205","90","24","0","176","81","33","106","0.297903","CEE77209-0E03-4CB2-9076-4CC8AACD2B27","0.463252","29","54","0.346265","CE1DEF8B-7F57-462C-91B4-5AE43F9703B2","39F706CF-4E6F-48ED-B66B-231C5D27FD0D","558D5F92-C888-442B-8581-FE854C62F8B8","239","30DDF115-78CA-4CC0-BC69-950E6CCCA660","44BDE929-0C36-42D6-8C1E-A0B126DA2FC8","D00D1BC0-E1BB-4202-8037-77ACA2C4E5DB","6E32C3E0-363D-4879-99D6-E879B9C9DDE3","227","255","78","95","242","44","178","183","234","35","215","178","59"]]

*/
CREATE   PROCEDURE [dbo].[sp_GenerationRandomArray](
    @SchemaName sysname,
    @TableName sysname
)
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @FullName nvarchar(256) = QUOTENAME(@SchemaName) + '.' + QUOTENAME(@TableName),
            @ObjectId int,
            @MsgCount int,
            @Array varchar(max),
            @MsgId uniqueidentifier = NEWID(),
            @StrMsg varchar(100);

    -- Получаем object_id один раз
    SET @ObjectId = OBJECT_ID(@FullName);
    
    IF @ObjectId IS NULL
    BEGIN
        EXEC audit.sp_Print 'Object not found';
        RETURN -1;
    END

    -- Генерируем количество записей (от 3 до 22)
    SET @MsgCount = ABS(CHECKSUM(NEWID())) % 20 + 3;
    SET @StrMsg = 'Generated 1 message with ' + CAST(@MsgCount AS varchar(25)) + ' Orders.';
    EXEC audit.sp_Print @StrMsg;

    -- Кэшируем метаданные колонок во временную таблицу
    SELECT 
        column_id,
        system_type_id,
        max_length,
        [Range]
    INTO #Cols
    FROM [dbo].[DataGeneration]
    WHERE object_id = @ObjectId;

    -- Если колонок нет, выходим
    IF NOT EXISTS (SELECT 1 FROM #Cols)
    BEGIN
        EXEC audit.sp_Print 'No columns in DataGeneration';
        RETURN -1;
    END;

    -- Генерируем весь JSON-массив одним пакетным запросом без циклов
    WITH Tally AS (
        SELECT TOP (@MsgCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS RowNum
        FROM sys.all_columns
    ),
    GeneratedRows AS (
        SELECT 
            t.RowNum,
            '[' + STRING_AGG(
                '"' + dbo.fn_GenerationRandomField(
                    c.system_type_id, 
                    c.max_length, 
                    RAND(CHECKSUM(NEWID())), -- Уникальный seed для каждой ячейки
                    NEWID(), 
                    c.[Range]
                ) + '"', 
                ','
            ) WITHIN GROUP (ORDER BY c.column_id) + ']' AS RowJson
        FROM Tally t
        CROSS JOIN #Cols c
        GROUP BY t.RowNum
    )
    SELECT @Array = '[' + STRING_AGG(CAST(RowJson AS varchar(max)), ',') WITHIN GROUP (ORDER BY RowNum) + ']'
    FROM GeneratedRows;

    -- Вставка результата
    IF @Array IS NOT NULL
    BEGIN
        INSERT INTO [mq].[MessageQueue] ([SessionId], [MessageId], [MessageBody], [MessageKey])
        VALUES (0, @MsgId, @Array, @SchemaName + '.' + @TableName);
    END
    ELSE
    BEGIN
        EXEC audit.sp_Print 'NULL msg skip';
    END
END
