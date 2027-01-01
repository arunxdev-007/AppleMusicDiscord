@echo off
setlocal
cd /d "%~dp0"
call build.cmd || exit /b 1
set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
for %%F in ("%CSC%") do set "WPF=%%~dpFWPF"
"%CSC%" /nologo /main:Tests /out:dist\Tests.exe /r:System.Web.Extensions.dll /lib:"%WPF%" /r:WindowsBase.dll,UIAutomationClient.dll,UIAutomationTypes.dll Program.cs Updates.cs Paths.cs Output.cs Activity.cs Preview.cs Quality.cs QualityDialog.cs Tests.cs || exit /b 1
dist\Tests.exe %* || exit /b 1
start /wait "" "dist\AppleMusicDiscord-Setup.exe" --verify "dist\AppleMusicDiscord.exe"
if errorlevel 1 exit /b 1
echo Embedded player matches.
