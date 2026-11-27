@echo off
rem Start UNDT Sim (development run, no licence). Builds bin\undt.dll and bin\UndtSim.exe first if they are missing.
setlocal
cd /d "%~dp0"
if exist "bin\UndtSim.exe" if exist "bin\undt.dll" goto run
call "%~dp0build.bat"
if errorlevel 1 goto fail
:run
start "" "%~dp0bin\UndtSim.exe" %*
exit /b 0
:fail
echo Build failed - see the messages above (Visual Studio 2019/2022 with C++ and .NET desktop workloads is required).
pause
exit /b 1
