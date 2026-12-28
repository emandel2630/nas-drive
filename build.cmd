@echo off
rem Builds NasDrive.exe with the C# compiler that ships with Windows (no SDK needed).
rem   build.cmd           build into dist\
rem   build.cmd install   build, copy to %LOCALAPPDATA%\NasDrive and add a Start Menu shortcut
setlocal
pushd "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (echo Could not find %CSC% & popd & exit /b 1)
if not exist dist mkdir dist

"%CSC%" /nologo /target:winexe /optimize+ /out:dist\NasDrive.exe /win32manifest:src\app.manifest /win32icon:src\app.ico ^
  /r:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll,System.Security.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll ^
  src\Core.cs src\Files.cs src\Filter.cs src\Sync.cs src\Wsl.cs src\Smart.cs src\Rclone.cs src\Ui.cs src\SyncUi.cs src\SmartUi.cs
if errorlevel 1 (popd & exit /b 1)
echo Built dist\NasDrive.exe

if /i not "%~1"=="install" (popd & exit /b 0)

set DEST=%LOCALAPPDATA%\NasDrive
if not exist "%DEST%" mkdir "%DEST%"
copy /y dist\NasDrive.exe "%DEST%\NasDrive.exe" >nul
if errorlevel 1 (echo Could not copy NasDrive.exe - exit NasDrive from its tray icon first. & popd & exit /b 1)
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Programs')+'\NasDrive.lnk');$s.TargetPath=$env:LOCALAPPDATA+'\NasDrive\NasDrive.exe';$s.Save()"
echo Installed to %DEST% (Start Menu: NasDrive)
popd
