@echo off
rem Builds and runs the engine smoke test. Optional argument: a network share to test native mapping,
rem e.g.  tests\smoke.cmd \\mynas\share
setlocal
rem Full paths, not pushd: on a \\wsl.localhost path pushd takes over a drive letter, even one in use.
set ROOT=%~dp0..\
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%ROOT%dist" mkdir "%ROOT%dist"
"%CSC%" /nologo /target:exe "/out:%ROOT%dist\smoke.exe" ^
  /r:System.dll,System.Core.dll,System.Web.Extensions.dll,System.Security.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll ^
  "%ROOT%src\Core.cs" "%ROOT%src\Files.cs" "%ROOT%src\Filter.cs" "%ROOT%src\Sync.cs" "%ROOT%src\Wsl.cs" "%ROOT%src\Smart.cs" "%ROOT%src\Rclone.cs" "%ROOT%tests\Smoke.cs"
if errorlevel 1 (exit /b 1)
copy /y "%ROOT%dist\smoke.exe" "%TEMP%\nasdrive-smoke.exe" >nul
"%TEMP%\nasdrive-smoke.exe" %*
set RC=%ERRORLEVEL%
del "%TEMP%\nasdrive-smoke.exe" >nul 2>&1
exit /b %RC%
