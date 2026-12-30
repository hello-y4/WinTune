@echo off
cd /d %~dp0
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" echo csc.exe not found & pause & exit /b 1
if not exist dist mkdir dist
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /out:dist\WinTune.exe /win32manifest:src\app.manifest /win32icon:src\app.ico /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Management.dll /reference:System.ServiceProcess.dll src\Catalog.cs src\Modules.cs src\OrgPolicy.cs src\Core.cs src\Theme.cs src\Program.cs src\Pages.cs
if %errorlevel%==0 (echo Build OK: dist\WinTune.exe) else (echo Build FAILED)
pause
