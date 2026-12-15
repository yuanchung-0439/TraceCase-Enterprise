@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
pushd "%~dp0" || exit /b 1
set "ACTION=%~1"
if not defined ACTION set "ACTION=desktop"
if /i "%ACTION%"=="desktop" goto preflight
if /i "%ACTION%"=="start" goto preflight
if /i "%ACTION%"=="status" goto preflight
if /i "%ACTION%"=="stop" goto preflight
if /i "%ACTION%"=="login" goto preflight
echo Usage: TraceCase.cmd [start^|stop^|status^|login]
popd
exit /b 2

:preflight
set "PG_SECRET="
set "OBJECT_SECRET="
set "METRICS_SECRET="
set "DASHBOARD_SECRET="
set "COMPOSE_PROFILES="
set "TRACECASE_OTLP="
set "STACK=docker.exe compose -p tracecase --env-file data\stack.env -f compose.yaml"
if exist data\protected.env set "STACK=%STACK% --env-file data\protected.env -f compose.protected.yaml"
docker.exe compose version >nul 2>&1
if errorlevel 1 goto needdocker
docker.exe context inspect --format "{{.Endpoints.docker.Host}}" | findstr.exe /b /i /c:"npipe://" >nul
if errorlevel 1 goto needdocker
docker.exe info >nul 2>&1
if not errorlevel 1 goto engine
if /i not "%ACTION%"=="desktop" goto needdocker
if not exist "%ProgramFiles%\Docker\Docker\Docker Desktop.exe" goto needdocker
start "" "%ProgramFiles%\Docker\Docker\Docker Desktop.exe"
echo 等待 Docker Desktop 啟動…
set /a WAITCOUNT=0
:waitdocker
timeout /t 2 /nobreak >nul
docker.exe info >nul 2>&1
if not errorlevel 1 goto engine
set /a WAITCOUNT+=1
if %WAITCOUNT% LSS 60 goto waitdocker
goto needdocker

:engine
docker.exe info --format "{{.OSType}}" | findstr.exe /ix /c:"linux" >nul
if errorlevel 1 goto needdocker
if exist "data\stack.env" goto dispatch
if /i "%ACTION%"=="desktop" goto init
if /i "%ACTION%"=="start" goto init
echo 找不到 data\stack.env，請確認已在原部署目錄操作。
goto failed

:init
if not exist data mkdir data
if not exist data goto failed
powershell.exe -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference='Stop';" ^
  "$volumes = docker.exe volume ls -q --filter label=com.docker.compose.project=tracecase;" ^
  "if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect Docker volumes.' };" ^
  "if ($volumes) { throw 'Existing volumes found. Restore the original data\stack.env first.' };" ^
  "$rng=[Security.Cryptography.RandomNumberGenerator]::Create();" ^
  "$lines=foreach($name in 'PG_SECRET','OBJECT_SECRET','METRICS_SECRET','DASHBOARD_SECRET') {" ^
  "$bytes=New-Object byte[] 24; $rng.GetBytes($bytes); $name+'='+[BitConverter]::ToString($bytes).Replace('-','').ToLowerInvariant() };" ^
  "$file=Join-Path (Get-Location).Path 'data\stack.env'; $tmp=$file+'.'+[Guid]::NewGuid();" ^
  "[IO.File]::WriteAllLines($tmp,[string[]]$lines,[Text.Encoding]::ASCII); [IO.File]::Move($tmp,$file)"
if errorlevel 1 goto failed

:dispatch
if /i "%ACTION%"=="stop" goto stop
if /i "%ACTION%"=="login" goto check
if /i "%ACTION%"=="status" goto status
echo 啟動 TraceCase，首次建置需要下載映像與套件。
%STACK% up --build --wait
if errorlevel 1 goto failed
goto check

:status
%STACK% ps -a
if errorlevel 1 goto failed

:check
%STACK% exec -T gateway python -m enterprise.desktop check
if errorlevel 1 goto failed
set /a WORKERS=0
for /f %%W in ('%STACK% ps --status running -q worker') do set /a WORKERS+=1 >nul
if not "%WORKERS%"=="2" goto failed
curl.exe --noproxy "*" -fsS --max-time 10 http://127.0.0.1:8095/api/config >nul
if errorlevel 1 goto failed
echo TraceCase 已就緒，兩個工作節點運行中。 http://127.0.0.1:8095
if /i "%ACTION%"=="desktop" start "" "http://127.0.0.1:8095"
if /i "%ACTION%"=="desktop" goto login
if /i "%ACTION%"=="login" goto login
goto success

:login
%STACK% exec gateway python -m enterprise.desktop login
if errorlevel 1 goto failed
goto success

:stop
%STACK% --profile monitor stop
if errorlevel 1 goto failed
echo 已停止 TraceCase，保留所有資料卷。
goto success

:needdocker
echo 請安裝或啟動 Docker Desktop 並使用本機 Linux 容器。
:failed
echo 操作失敗，請檢查上方訊息與 docs\deploy.md。
if /i "%ACTION%"=="desktop" pause
popd
exit /b 1

:success
popd
exit /b 0
