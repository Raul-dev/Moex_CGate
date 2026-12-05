# By default: ./start.ps1
# This script build and deploy database CGate to local MSSQL server
# Run Rabbit docker container and MQ service docker container
#
# Parameters:
# $IsDockerSql=$true - Run docker MSSQL server container with database CGate from \images\mssql\dacpac\CGate.dacpac
#
# $MqPrefetch=50000 - RabbitMQ prefetch (unacked window) for order workers
# $MqFlushMs=500 - buffer flush interval, ms
# Send test messages FROM table [CGate].[mq].[MessageQueue] to Rabbit by command:
# .\services\mq\MQ\bin\Release\net10.0\MQ.exe SendMsg -d CGate -t mssql

Param (
    [parameter(Mandatory=$false)][bool]$IsUpdate=$false,
    [parameter(Mandatory=$false)][bool]$IsDockerSql=$false,
    [parameter(Mandatory=$false)][bool]$IsRecreateDockerContainer=$true,
    [parameter(Mandatory=$false)][bool]$NoLoadTester=$false,
    [parameter(Mandatory=$false)][bool]$NoRabbitBrowser=$false,
    [parameter(Mandatory=$false)][int]$MqPrefetch=50000,
    [parameter(Mandatory=$false)][int]$MqFlushMs=500
  )
  
function Test-Administrator  
{  
    [OutputType([bool])]
    param()
    process {
        [Security.Principal.WindowsPrincipal]$user = [Security.Principal.WindowsIdentity]::GetCurrent();
        return $user.IsInRole([Security.Principal.WindowsBuiltinRole]::Administrator);
    }
}

function Test-Docker
{  
    [OutputType([bool])]
    param()
    # ==============================================================================
    # ПРОВЕРКА И ПЕРЕЗАПУСК DOCKER (ЕСЛИ СВЯЗЬ СЛОМАНА)
    # ==============================================================================

    Write-Host "Проверка связи с Docker..." -ForegroundColor Cyan

    # Проверяем, отвечает ли Docker-демон
    $dockerCheck = docker ps 2>$null
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Ошибка: Связь с Docker потеряна (канал закрыт)." -ForegroundColor Red
        Write-Host "Попытка перезапуска служб Docker..." -ForegroundColor Yellow

        # Принудительно перезапускаем все службы Windows, связанные с Docker
        Restart-Service *docker* -Force

        # Ждем, пока Docker полностью поднимется (обычно требуется время)
        Write-Host "Ожидание запуска Docker-демона (30 секунд)..." -ForegroundColor Yellow
        Start-Sleep -Seconds 30
        
        # Вторая проверка после перезапуска
        docker info > $null 2>&1
        if ($LASTEXITCODE -ne 0) {
            Write-Host "Критическая ошибка: Не удалось восстановить связь с Docker." -ForegroundColor Red
            Write-Host "Пожалуйста, перезапустите Docker Desktop вручную." -ForegroundColor Red
            Read-Host "Нажмите Enter для выхода..."
            exit
        }
        Write-Host "Связь с Docker успешно восстановлена!" -ForegroundColor Green
    } else {
        Write-Host "Docker работает нормально, продолжаем..." -ForegroundColor Green
    }

    if((docker ps 2>&1) -match '^(?!error)'){
     Write-Host "Docker is running"
     return $true
    }
    return $false
}

function MergeUser
{
  Param (
    [string]$lTargetServerName,
    [string]$lTargetDBname,
    [string]$lSQLuser,
    [string]$lSQLpwd
    )
    try{
        $lSqlCmd = "
            IF SUSER_ID('"+$lSQLuser+"') IS NULL
                CREATE LOGIN ["+$lSQLuser+"] WITH PASSWORD = N'"+$lSQLpwd+"', DEFAULT_DATABASE=[master], DEFAULT_LANGUAGE=[us_english], CHECK_EXPIRATION=OFF, CHECK_POLICY=OFF
            
            IF USER_ID('"+$lSQLuser+"') IS NULL
                 CREATE USER ["+$lSQLuser+"] FOR LOGIN ["+$lSQLuser+"] WITH DEFAULT_SCHEMA=[dbo]
            ALTER ROLE db_owner ADD MEMBER ["+$lSQLuser+"];
            "
        sqlcmd -S $lTargetServerName  -d $lTargetDBname -Q $lSqlCmd
        return 0
    }
    catch {
        Write-Host "An error occurred:" -fore red
        Write-Host $_ -fore red
        return -1
    }
}

try{
    $CurrentPath = Get-Location

    $TargetServerName="localhost";
    $TargetDBname="CGate";
    $ErrorActionPreference = "Stop";
    
    # === БЛОК ПРОВЕРКИ И УСТАНОВКИ SSDT ДЛЯ MSBUILD ===
    Write-Host "Проверка окружения Visual Studio перед сборкой..." -ForegroundColor Cyan
    
    # Запускаем скрипт установки SSDT
    & .\Install-Ssdt.ps1
    
    # Проверяем код возврата скрипта установки. Если он вернул ошибку, прерываем выполнение start.ps1
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Сборка остановлена: компонент SSDT отсутствует, а его автоматическая установка завершилась ошибкой."
        exit 1
    }
    # =================================================
    if($IsUpdate -eq $true){
        try{
            Invoke-RestMethod -Method Post -Uri http://localhost:8090/v1/mq/service/stop -ErrorAction SilentlyContinue
        } catch {
        }
    }

    Set-Location $CurrentPath
    if(-Not (Test-Path  .\services\mq\MQ\bin\Release\net9.0\MQ.exe)){
        dotnet build .\services\mq\MQ\MQ.csproj -c Release
    }
    if ($IsDockerSql ){
      [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
      Write-Host "UNSAVE CLR не создать на LINUX MS-SQL2022. В бранче basic база без Rabbit CLR.
Используйте бранч Basic для создания и тестирования контейнера LINUX MS-SQL2022." -ForegroundColor Red
      exit
    }

    #Deploy DB CGate
    Set-Location "./dbprojects/dbmssql/CGate/ScriptsFolder"

    if ($IsDockerSql ) {
        ./dbdeploy -TargetServerName $TargetServerName -TargetDBname $TargetDBname -PublishMode "Build" -IsRebuild $true
    } else {
        ./dbdeploy -TargetServerName $TargetServerName -TargetDBname $TargetDBname -PublishMode "DeployOnly" -IsRebuild $true
    }
    
    if ($LASTEXITCODE -eq -1)
    {
      Set-Location $CurrentPath
      exit
    }
    Set-Location $CurrentPath
    Copy-Item -Path .\dbprojects\dbmssql\CGate\bin\Release\*.* -Destination .\images\mssql\dacpac\ -Force
    if (-Not $IsDockerSql ) {
        $res = MergeUser $TargetServerName $TargetDBname "CGateUser" "MyPassword321!"
        IF ($LASTEXITCODE -ne 0 -or $res -ne 0){
            throw "Create user CGateUser failed."
        }
        Set-Location $CurrentPath
    }
    
    #Deploy DB Log
    Set-Location "./dbprojects/dbmssql/Log/ScriptsFolder"
    $LogDBname = "Log"
    if ($IsDockerSql ) {
        ./dbdeploy -TargetServerName $TargetServerName -TargetDBname $LogDBname -PublishMode "Build" -IsRebuild $true
    } else {
        ./dbdeploy -TargetServerName $TargetServerName -TargetDBname $LogDBname -PublishMode "DeployOnly" -IsRebuild $true
    }
    
    if ($LASTEXITCODE -eq -1)
    {
      Set-Location $CurrentPath
      exit
    }
    Set-Location $CurrentPath
    Copy-Item -Path .\dbprojects\dbmssql\Log\bin\Release\*.* -Destination .\images\mssql\dacpac\ -Force
    if (-Not $IsDockerSql ) {
        $res = MergeUser $TargetServerName $LogDBname "CGateUser" "MyPassword321!"
        IF ($LASTEXITCODE -ne 0 -or $res -ne 0){
            throw "Create user CGateUser failed."
        }
        Set-Location $CurrentPath
    }

    #dotnet dev-certs https --trust  -Эта штука просит нажать Yes, меняем её
    # ==============================================================================
    # БЕСШУМНАЯ ГЕНЕРАЦИЯ И ИМПОРТ HTTPS СЕРТИФИКАТА РАЗРАБОТЧИКА
    # ==============================================================================
    Write-Host "Проверка HTTPS сертификата разработчика..." -ForegroundColor Cyan
    
    # 1. Проверяем, есть ли уже валидный сертификат
    $certCheck = dotnet dev-certs https --check
    if ($certCheck -match "A valid certificate was found") {
        Write-Host "Валидный сертификат уже существует." -ForegroundColor Green
    } else {
        Write-Host "Генерация нового сертификата..." -ForegroundColor Cyan
        $tempCertPath = "$env:TEMP\localhost_dev.crt"
        
        # 2. ИСПРАВЛЕНИЕ: Добавляем --format PEM. Теперь команда отрабатывает БЕЗ ОКОН И ПАРОЛЕЙ!
        & dotnet dev-certs https -ep $tempCertPath --format PEM -np
        
        Write-Host "Принудительный бесшумный импорт сертификата в Root..." -ForegroundColor Cyan
        
        # 3. Импортируем полученный PEM-сертификат в доверенные корневые центры
        if (Test-Path $tempCertPath) {
            & certutil.exe -user -addstore Root $tempCertPath > $null
            
            # Чистим временный файл
            Remove-Item $tempCertPath -Force
            Write-Host "УСПЕШНО: Сертификат разработки .NET импортирован полностью молча!" -ForegroundColor Green
        } else {
            Write-Warning "Не удалось экспортировать сертификат во временный файл."
        }
    }
    # ==============================================================================

    if($IsUpdate -eq $true){
        try{
            Invoke-RestMethod -Method Post -Uri http://localhost:8090/v1/mq/service/start -ErrorAction SilentlyContinue
        } catch {
        }
        exit
    }
    # Открыть RabbitMQ Management UI в браузере, когда брокер поднимется.
    # Пароль в URL браузеры не подставляют в форму логина, поэтому логин/пароль
    # копируются в буфер обмена для вставки.
    if (-not $NoRabbitBrowser) {
        $rabbitUrl = 'http://localhost:15672/'
        Start-Job -ScriptBlock {
            param($url)
            for ($i = 0; $i -lt 90; $i++) {
                $client = New-Object System.Net.Sockets.TcpClient
                try {
                    $iar = $client.BeginConnect('localhost', 15672, $null, $null)
                    if ($iar.AsyncWaitHandle.WaitOne(1000) -and $client.Connected) {
                        Start-Process $url
                        return
                    }
                } catch { } finally { $client.Close() }
                Start-Sleep -Seconds 2
            }
        } -ArgumentList $rabbitUrl | Out-Null
        try { Set-Clipboard -Value 'admin / admin' } catch { }
        Write-Host 'RabbitMQ UI: http://localhost:15672/  (admin / admin скопированы в буфер обмена)' -ForegroundColor Cyan
    }
    # Build and start the MoexLoadTester WPF publisher (mq.MessageQueue -> RabbitMQ).
    if (-not $NoLoadTester) {
        $loadTesterProj = Join-Path $CurrentPath 'Tools\MoexLoadTester\MoexLoadTester.Wpf\MoexLoadTester.Wpf.csproj'
        $loadTesterExe = Join-Path $CurrentPath 'Tools\MoexLoadTester\MoexLoadTester.Wpf\bin\Release\net10.0-windows\MoexLoadTester.Wpf.exe'
        if (-not (Test-Path $loadTesterProj)) {
            Write-Host 'MoexLoadTester: project not found - skipped.' -ForegroundColor Yellow
        } else {
            Write-Host 'MoexLoadTester: Release build...' -ForegroundColor Cyan
            try {
                dotnet build $loadTesterProj -c Release --nologo
                if ($LASTEXITCODE -eq 0 -and (Test-Path $loadTesterExe)) {
                    Start-Process -FilePath $loadTesterExe -WorkingDirectory (Split-Path $loadTesterExe)
                    Write-Host 'MoexLoadTester started.' -ForegroundColor Green
                } else {
                    Write-Host 'MoexLoadTester: build failed.' -ForegroundColor Red
                }
            } catch {
                Write-Host ('MoexLoadTester: build/run failed: ' + $_.Exception.Message) -ForegroundColor Yellow
            }
        }
    }
    # Параметры MQ-воркера: префетч и интервал сброса буфера (compose подставляет их).
    $env:MQ_PREFETCH = "$MqPrefetch"
    $env:MQ_FLUSH_MS = "$MqFlushMs"
    if(-Not (Test-Docker)){
        throw "DOCKER is not running. Visit and download https://docs.docker.com/docker-for-windows/install/ "
    }
    Set-Location $CurrentPath
    if ($IsRecreateDockerContainer){
        docker compose -f docker-compose.sqldacpac.yml down -v
        docker compose down -v
    }
    if (-Not $IsDockerSql ) {
        docker compose down -v
        docker compose up --build
    } else {
        
        docker compose -f docker-compose.sqldacpac.yml up -d
        Start-Sleep -Seconds 5
        docker inspect -f '{{.State.Health.Status}}' cgatemssql
        do {
            Start-Sleep -Seconds 10
            docker logs --tail 20 cgatemssql
        } while((docker inspect -f '{{.State.Health.Status}}' cgatemssql) -eq "unhealthy" )
        #MSSQL server IP
        #docker inspect -f "{{.NetworkSettings.IPAddress}}" cgatemssql
        
        docker compose --env-file .env.sqlimage up 
    
    }
} catch {
  
  Write-Host "An error occurred:" -fore red
  Write-Host $_ -fore red
  Write-Host "Stack:"
  Write-Host $_.ScriptStackTrace
  $ExitCode = -1
}
finally {
    Set-Location -Path $CurrentPath
    exit $ExitCode
}    
