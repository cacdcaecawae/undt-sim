@echo off
rem Build UNDT Sim. Visual Studio 2019 / 2022 (Community, Professional, Enterprise or Build Tools) is located with vswhere;
rem it needs "Desktop development with C++" (MSVC + CMake) and ".NET desktop development" (Roslyn csc). No paths are hard-coded.
rem   build.bat                          -> bin\undt.dll (engine\, CMake + MSVC, /MT, KERNEL32 only) + bin\UndtSim.exe (app\src\, C# 7.3, .NET Framework 4.8)
rem                                         + bin\TpacGrab.exe (grab\src\, the isolated TPAC acquisition process; no SDK reference, --mock always works)
rem                                         + bin\TpacGrabSdk.dll (grab\sdk\, the real-device part) only when the TPAC OEMPA SDK runtime is in ext\tpac\
rem                                           (or in the folder named by UNDT_TPAC_SDK); without it everything else still builds with zero warnings
rem   build.bat engine                   -> bin\undt.dll only
rem   build.bat grab                     -> bin\TpacGrab.exe (+ bin\TpacGrabSdk.dll) only
rem   build.bat test NAME DIR [DIR...]   -> app\tests\NAME.cs + app\src\DIR\*.cs into bin\NAME.exe, then run it (set NORUN=1 to only compile)
rem   build.bat py [pytest args]         -> Python tests in python\ with .venv (UNDT_CMAKE = the cmake found here, for the hook-DLL test);
rem                                         the default set (no args / -q) runs as two parallel processes via python\run_tests.py
setlocal
cd /d "%~dp0"
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" (
  echo build: vswhere.exe not found - install Visual Studio 2019 or 2022 ^(Community or Build Tools^)
  exit /b 1
)
set "Q=%TEMP%\undt_sim_vswhere.txt"
set "CSC="
"%VSWHERE%" -latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\Roslyn\csc.exe > "%Q%"
set /p CSC=<"%Q%"
set "VS="
set "VSVER="
"%VSWHERE%" -latest -products * -version "[16.0,19.0)" -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath > "%Q%"
set /p VS=<"%Q%"
"%VSWHERE%" -latest -products * -version "[16.0,19.0)" -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationVersion > "%Q%"
set /p VSVER=<"%Q%"
del "%Q%" >nul 2>nul
set "GEN="
if "%VSVER:~0,3%"=="16." set "GEN=Visual Studio 16 2019"
if "%VSVER:~0,3%"=="17." set "GEN=Visual Studio 17 2022"
if "%VSVER:~0,3%"=="18." set "GEN=Visual Studio 18 2026"
set "CMAKE=%VS%\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
if not exist "%CMAKE%" for %%c in (cmake.exe) do set "CMAKE=%%~$PATH:c"
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist bin mkdir bin

if /i "%1"=="py" goto py
if /i "%1"=="grab" goto grabonly
if /i "%1"=="test" (
  if not exist bin\undt.dll call :engine
) else (
  call :engine || exit /b 1
)
if /i "%1"=="engine" exit /b 0
if not exist bin\undt.dll echo WARNING: bin\undt.dll was not built - the app opens but cannot simulate
if not exist "%CSC%" (
  echo build: Roslyn csc.exe not found - install the ".NET desktop development" workload
  exit /b 1
)
set REFS=/r:"%FW%\System.Windows.Forms.dll" /r:"%FW%\System.Drawing.dll" /r:"%FW%\System.Web.Extensions.dll" /r:"%FW%\System.Xaml.dll" /r:"%FW%\WPF\PresentationCore.dll" /r:"%FW%\WPF\PresentationFramework.dll" /r:"%FW%\WPF\WindowsBase.dll" /r:"%FW%\WPF\WindowsFormsIntegration.dll"
set OPTS=/nologo /langversion:7.3 /codepage:65001 /platform:anycpu /optimize+ %REFS% /resource:app\src\UI\art\app.ico,UndtSim.app.ico
if /i "%1"=="test" goto test
"%CSC%" %OPTS% /target:winexe /win32icon:app\src\UI\art\app.ico /out:bin\UndtSim.exe /recurse:app\src\*.cs || exit /b 1
echo built bin\UndtSim.exe
call :grab || exit /b 1
exit /b 0

:grabonly
if not exist "%CSC%" (
  echo build: Roslyn csc.exe not found - install the ".NET desktop development" workload
  exit /b 1
)
call :grab
exit /b %errorlevel%

rem x64 + /unsafe: undt.dll and the SDK wrappers (csDriverOEMPA*.dll, AMD64 mixed-mode) are 64-bit; the A-scan callback buffers are void*.
:grab
set GOPTS=/nologo /langversion:7.3 /codepage:65001 /platform:x64 /unsafe /optimize+
"%CSC%" %GOPTS% /r:"%FW%\System.Web.Extensions.dll" /target:exe /out:bin\TpacGrab.exe /recurse:grab\src\*.cs || exit /b 1
echo built bin\TpacGrab.exe
set "TPAC=%UNDT_TPAC_SDK%"
if not defined TPAC set "TPAC=ext\tpac"
if not exist "%TPAC%\csDriverOEMPA.dll" goto nosdk
set TREFS=
for %%d in (csDriverOEMPA csDriverOEMPA1 csDriverOEMPA2 csDriverOEMPAmini csDriverOEMPAmax csDriverOEMPAmicro csDriverOEMMC) do call set TREFS=%%TREFS%% /r:"%TPAC%\%%d.dll"
rem TRACE: keep Trace.WriteLine (SDK session diagnostics go to stderr); without it csc drops those calls.
"%CSC%" %GOPTS% /define:TRACE /r:bin\TpacGrab.exe /r:"%FW%\System.Windows.Forms.dll" %TREFS% /target:library /out:bin\TpacGrabSdk.dll /recurse:grab\sdk\*.cs || exit /b 1
echo built bin\TpacGrabSdk.dll
exit /b 0
:nosdk
rem a TpacGrabSdk.dll left from an earlier SDK build would no longer match TpacGrab.exe
if exist bin\TpacGrabSdk.dll del /q bin\TpacGrabSdk.dll
echo skipped bin\TpacGrabSdk.dll: no TPAC SDK runtime in "%TPAC%" - TpacGrab.exe runs with --mock only
exit /b 0

:test
set NAME=%2
set SRCS=
shift
shift
:loop
if "%1"=="" goto go
set SRCS=%SRCS% /recurse:app\src\%1\*.cs
shift
goto loop
:go
"%CSC%" %OPTS% /target:exe /main:%NAME% /out:bin\%NAME%.exe app\tests\%NAME%.cs %SRCS% || exit /b 1
if "%NORUN%"=="1" exit /b 0
bin\%NAME%.exe
exit /b %errorlevel%

:py
if not exist .venv\Scripts\python.exe (
  echo build: no .venv - see README.md "Python" to create it
  exit /b 1
)
set "ARGS=%*"
set "ARGS=%ARGS:~3%"
set "UNDT_CMAKE=%CMAKE%"
cd /d "%~dp0python"
rem the default set (no args, or just -q) is over 15 s in one process: run_tests.py runs it as two processes at once and checks
rem that the two groups add up to the default collection; any other args go straight to pytest
set "RUN=-m pytest"
if "%~2"=="" set "RUN=run_tests.py"
if "%~2"=="-q" if "%~3"=="" set "RUN=run_tests.py"
..\.venv\Scripts\python.exe %RUN% %ARGS%
exit /b %errorlevel%

:engine
if not defined GEN (
  echo build: no Visual Studio 2019/2022 with the C++ workload found - cannot build bin\undt.dll
  exit /b 1
)
if not exist "%CMAKE%" (
  echo build: cmake not found ^(Visual Studio's C++ CMake tools or PATH^)
  exit /b 1
)
"%CMAKE%" -S engine -B .build\undt -G "%GEN%" -A x64 -DUNDT_TEST_HOOKS=OFF >nul || exit /b 1
"%CMAKE%" --build .build\undt --config Release || exit /b 1
copy /y .build\undt\Release\undt.dll bin\undt.dll >nul || exit /b 1
echo built bin\undt.dll
exit /b 0
