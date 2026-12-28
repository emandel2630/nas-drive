@echo off
rem Builds and runs the sync tests in a temporary folder. Optional argument: a folder on a connected
rem NAS drive to use as the NAS side, e.g.  tests\sync.cmd Z:\   (a test folder is made there and removed).
rem A second argument does the same for the PC side, e.g. a \\wsl.localhost folder. --claude also asks Claude.
setlocal
rem Full paths, not pushd: on a \\wsl.localhost path pushd takes over a drive letter, even one in use.
set ROOT=%~dp0..\
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set EXE=%TEMP%\nasdrive-sync-tests-%RANDOM%%RANDOM%.exe
"%CSC%" /nologo /target:exe "/out:%EXE%" ^
  /r:System.dll,System.Core.dll,System.Web.Extensions.dll,System.Security.dll ^
  "%ROOT%src\Core.cs" "%ROOT%src\Files.cs" "%ROOT%src\Filter.cs" "%ROOT%src\Sync.cs" "%ROOT%src\Wsl.cs" "%ROOT%src\Smart.cs" "%ROOT%tests\SyncTests.cs" "%ROOT%tests\SmartTests.cs"
if errorlevel 1 (exit /b 1)
"%EXE%" %*
set RC=%ERRORLEVEL%
del "%EXE%" >nul 2>&1
exit /b %RC%
