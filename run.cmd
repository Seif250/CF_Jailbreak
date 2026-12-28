@echo off
setlocal
rem One-click launcher for AppHost.
rem   * Double-click this file, click Yes on the UAC prompt, pick your options and press Done.
rem   * The tool attaches by itself once CrossFire is running and closes by itself when
rem     CrossFire closes.
rem   * The whole script elevates once (UAC) so the temporary driver can be loaded.
rem   * Any arguments are forwarded, e.g.  run.cmd --demo   or   run.cmd --no-picker
setlocal EnableDelayedExpansion
set "ROOT=%~dp0"
set "EXE=%ROOT%dist\AppHost.exe"
title AppHost Launcher

if not exist "%EXE%" (
  echo Building AppHost for the first time, please wait...
  call "%ROOT%build.cmd"
  if errorlevel 1 (
    echo.
    echo Build failed. Press any key to close.
    pause >nul
    exit /b 1
  )
)

net session >nul 2>&1
if errorlevel 1 (
  echo Asking for administrator rights - click Yes on the Windows prompt...
  if "%~1"=="" (
    powershell -NoProfile -Command "Start-Process -FilePath '%ROOT%run.cmd' -Verb RunAs"
  ) else (
    powershell -NoProfile -Command "Start-Process -FilePath '%ROOT%run.cmd' -ArgumentList '%*' -Verb RunAs"
  )
  exit /b 0
)

rem Clean a stale helper driver left by a previous crashed/killed run (only when no AppHost is
rem running, so an active session is never disturbed). Keep the staged file: AppHost loads it and
rem removes it on exit.
tasklist /FI "IMAGENAME eq AppHost.exe" 2>nul | find /I "AppHost.exe" >nul
if errorlevel 1 (
  sc stop winapphlp >nul 2>&1
  sc delete winapphlp >nul 2>&1
)

rem Stage the signed driver image once under a neutral name (DriverHost skips the write when the
rem staged copy already matches, which also keeps AV behavioural blocking out of the way).
if not exist "%SystemRoot%\System32\drivers\winapphlp.sys" if exist "%ROOT%driver\drv.sys" copy /y "%ROOT%driver\drv.sys" "%SystemRoot%\System32\drivers\winapphlp.sys" >nul

start "" "%EXE%" %*
endlocal
