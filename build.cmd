@echo off
rem Builds NasDrive.exe with the C# compiler that ships with Windows (no SDK needed).
rem   build.cmd           build into dist\
rem   build.cmd install   build, copy to %LOCALAPPDATA%\NasDrive and add a Start Menu shortcut
setlocal
rem Full paths, not pushd: on a \\wsl.localhost path pushd takes over a drive letter, even one in use.
set ROOT=%~dp0
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (echo Could not find %CSC% & exit /b 1)
if not exist "%ROOT%dist" mkdir "%ROOT%dist"

"%CSC%" /nologo /target:winexe /optimize+ "/out:%ROOT%dist\NasDrive.exe" "/win32manifest:%ROOT%src\app.manifest" "/win32icon:%ROOT%src\app.ico" ^
  /r:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll,System.Security.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll ^
  "%ROOT%src\Core.cs" "%ROOT%src\Files.cs" "%ROOT%src\Filter.cs" "%ROOT%src\Sync.cs" "%ROOT%src\Wsl.cs" "%ROOT%src\Smart.cs" "%ROOT%src\Rclone.cs" "%ROOT%src\Ui.cs" "%ROOT%src\SyncUi.cs" "%ROOT%src\SyncPanel.cs" "%ROOT%src\Control.cs" "%ROOT%src\SmartUi.cs"
if errorlevel 1 (exit /b 1)
echo Built dist\NasDrive.exe

if /i not "%~1"=="install" (exit /b 0)

set DEST=%LOCALAPPDATA%\NasDrive
if not exist "%DEST%" mkdir "%DEST%"
copy /y "%ROOT%dist\NasDrive.exe" "%DEST%\NasDrive.exe" >nul
if errorlevel 1 (echo Could not copy NasDrive.exe - exit NasDrive from its tray icon first. & exit /b 1)
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Programs')+'\NasDrive.lnk');$s.TargetPath=$env:LOCALAPPDATA+'\NasDrive\NasDrive.exe';$s.Save()"
echo Installed to %DEST% (Start Menu: NasDrive)
