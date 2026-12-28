@echo off
setlocal
rem Removes the temporary kernel helper left behind by an interrupted AppHost run.
rem Double-click, click Yes on the UAC prompt, and wait for "Cleanup done".
title AppHost Cleanup

net session >nul 2>&1
if errorlevel 1 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b 0
)

tasklist /FI "IMAGENAME eq AppHost.exe" 2>nul | find /I "AppHost.exe" >nul
if not errorlevel 1 (
  echo AppHost.exe is still running. Close it first ^(hold END in game or end it from Task Manager^), then run this again.
  pause
  exit /b 1
)

sc stop winapphlp >nul 2>&1
sc delete winapphlp >nul 2>&1
del /f /q "%SystemRoot%\System32\drivers\winapphlp.sys" >nul 2>&1

sc query winapphlp >nul 2>&1
if errorlevel 1 (
  echo Cleanup done. No helper driver is registered.
) else (
  echo Service still present; a reboot will remove it. Driver file deleted: 
  if exist "%SystemRoot%\System32\drivers\winapphlp.sys" (echo NO) else (echo YES)
)
timeout /t 4 /nobreak >nul
endlocal
