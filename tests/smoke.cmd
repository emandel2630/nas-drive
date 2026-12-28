@echo off
rem Builds and runs the engine smoke test. Optional argument: a network share to test native mapping,
rem e.g.  tests\smoke.cmd \\mynas\share
setlocal
pushd "%~dp0.."
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist dist mkdir dist
"%CSC%" /nologo /target:exe /out:dist\smoke.exe ^
  /r:System.dll,System.Core.dll,System.Web.Extensions.dll,System.Security.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll ^
  src\Core.cs src\Files.cs src\Filter.cs src\Sync.cs src\Wsl.cs src\Rclone.cs tests\Smoke.cs
if errorlevel 1 (popd & exit /b 1)
copy /y dist\smoke.exe "%TEMP%\nasdrive-smoke.exe" >nul
"%TEMP%\nasdrive-smoke.exe" %*
set RC=%ERRORLEVEL%
del "%TEMP%\nasdrive-smoke.exe" >nul 2>&1
popd
exit /b %RC%
