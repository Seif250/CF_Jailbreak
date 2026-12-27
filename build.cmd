@echo off
setlocal
rem Build AppHost with the .NET Framework 4.x compiler that ships with Windows (no SDK needed).
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo Could not find csc.exe at "%CSC%"
  exit /b 1
)
if not exist "%~dp0dist" mkdir "%~dp0dist"
set RES=
if exist "%~dp0driver\drv.sys" set RES=/resource:"%~dp0driver\drv.sys",AppDrv
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 ^
  /win32manifest:"%~dp0app.manifest" ^
  /out:"%~dp0dist\AppHost.exe" ^
  %RES% ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  "%~dp0src\*.cs"
if errorlevel 1 (
  echo BUILD FAILED
  exit /b 1
)
echo Built "%~dp0dist\AppHost.exe"
endlocal
