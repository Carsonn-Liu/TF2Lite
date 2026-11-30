@echo off
setlocal
cd /d "%~dp0"
rem Builds TF2Lite.exe and TF2Background.exe with the .NET Framework 4 compiler that ships with Windows.
rem LibreHardwareMonitorLib.dll (MPL-2.0) must sit next to this script or in out\ (see README).
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist out mkdir out
set LHM=LibreHardwareMonitorLib.dll
if exist out\LibreHardwareMonitorLib.dll set LHM=out\LibreHardwareMonitorLib.dll
if not exist "%LHM%" (
  echo LibreHardwareMonitorLib.dll not found. Put it next to build.bat or in out\.
  exit /b 1
)
"%CSC%" /nologo /optimize /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:"%LHM%" /out:out\TF2Lite.exe src\TF2Lite.cs || exit /b 1
"%CSC%" /nologo /optimize /target:winexe /r:System.Drawing.dll /r:System.Windows.Forms.dll /out:out\TF2Background.exe src\TF2Background.cs || exit /b 1
if not exist out\LibreHardwareMonitorLib.dll copy /y "%LHM%" out\ >nul
copy /y start_monitor.ps1 out\ >nul
xcopy /e /i /y /q themes out\themes >nul
echo Built out\TF2Lite.exe and out\TF2Background.exe