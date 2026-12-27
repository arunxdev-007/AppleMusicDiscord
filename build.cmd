@echo off
setlocal
cd /d "%~dp0"
set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist dist mkdir dist
"%CSC%" /nologo /target:winexe /optimize+ /win32icon:app.ico /out:dist\AppleMusicDiscord.exe /r:System.Web.Extensions.dll Program.cs || exit /b 1
"%CSC%" /nologo /target:winexe /optimize+ /win32icon:app.ico /out:dist\AppleMusicDiscord-Setup.exe /resource:dist\AppleMusicDiscord.exe,Player Setup.cs || exit /b 1
powershell.exe -NoProfile -Command "$ErrorActionPreference='Stop'; $h=[Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes('dist\AppleMusicDiscord-Setup.exe')); [IO.File]::WriteAllText('dist\SHA256.txt',[BitConverter]::ToString($h).Replace('-','')+'  AppleMusicDiscord-Setup.exe')"
