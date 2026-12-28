@echo off
rem Builds and runs the sync tests in a temporary folder. Optional argument: a folder on a connected
rem NAS drive to use as the NAS side, e.g.  tests\sync.cmd Z:\   (a test folder is made there and removed).
rem A second argument does the same for the PC side, e.g. a \\wsl.localhost folder. --claude also asks Claude.
setlocal
pushd "%~dp0.."
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set EXE=%TEMP%\nasdrive-sync-tests-%RANDOM%%RANDOM%.exe
"%CSC%" /nologo /target:exe "/out:%EXE%" ^
  /r:System.dll,System.Core.dll,System.Web.Extensions.dll,System.Security.dll ^
  src\Core.cs src\Files.cs src\Filter.cs src\Sync.cs src\Wsl.cs src\Smart.cs tests\SyncTests.cs tests\SmartTests.cs
if errorlevel 1 (popd & exit /b 1)
"%EXE%" %*
set RC=%ERRORLEVEL%
del "%EXE%" >nul 2>&1
popd
exit /b %RC%
