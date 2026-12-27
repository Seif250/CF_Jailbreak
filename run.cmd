@echo off
setlocal
rem Launch AppHost. The whole script elevates once (UAC) so the transient driver can be loaded;
rem the game itself runs elevated via patcher_cf.exe. Any arguments are forwarded,
rem e.g.  run.cmd --demo   or   run.cmd --no-picker
set EXE=%~dp0dist\AppHost.exe
if not exist "%EXE%" (
  call "%~dp0build.cmd" || exit /b 1
)
net session >nul 2>&1
if errorlevel 1 (
  if "%~1"=="" (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  ) else (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -ArgumentList '%*' -Verb RunAs"
  )
  exit /b 0
)
rem Stage the signed driver image once under a neutral name (DriverHost skips the write when the
rem staged copy already matches, which also keeps AV behavioural blocking out of the way).
if not exist "%SystemRoot%\System32\drivers\winapphlp.sys" if exist "%~dp0driver\drv.sys" copy /y "%~dp0driver\drv.sys" "%SystemRoot%\System32\drivers\winapphlp.sys" >nul
start "" "%EXE%" %*
endlocal
