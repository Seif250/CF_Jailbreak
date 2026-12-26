@echo off
setlocal
rem Launch CFESP in attach mode, elevating if needed (the game runs elevated via patcher_cf.exe).
rem Any arguments are forwarded, e.g.:  run.cmd --diag   or   run.cmd --demo
set EXE=%~dp0dist\CFESP.exe
if not exist "%EXE%" (
  call "%~dp0build.cmd" || exit /b 1
)
net session >nul 2>&1
if errorlevel 1 (
  if "%~1"=="" (
    powershell -NoProfile -Command "Start-Process -FilePath '%EXE%' -Verb RunAs"
  ) else (
    powershell -NoProfile -Command "Start-Process -FilePath '%EXE%' -ArgumentList '%*' -Verb RunAs"
  )
  exit /b 0
)
start "" "%EXE%" %*
endlocal
