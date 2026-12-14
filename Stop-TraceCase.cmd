@echo off
setlocal DisableDelayedExpansion
pushd "%~dp0" || exit /b 1
call TraceCase.cmd stop
set "RESULT=%ERRORLEVEL%"
popd
exit /b %RESULT%
