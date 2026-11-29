@echo off
rem UNDT Sim tests.
rem   test.bat        -> C# tests: UndtTests (engine ABI, project files, geometry, live engine) + UiSmokeTest (workbench, model tree, realtime/manual, drawer, narrow screen; screenshots in bin\ui_*.png)
rem   test.bat py     -> the above + Python default suite (python\, pytest -q, parity excluded, about 15 s)
rem   test.bat all    -> the above + full Python suite incl. CPU / GPU / Python parity against bin\undt.dll (pytest -m "" -q)
setlocal
cd /d "%~dp0"
call "%~dp0build.bat" test UndtTests Sim || exit /b 1
rem TpacGrab.exe before UiSmokeTest: its calibration-wizard run drives bin\TpacGrab.exe --mock end to end (a clean checkout must not skip it)
call "%~dp0build.bat" grab || exit /b 1
call "%~dp0build.bat" test UiSmokeTest Sim UI Controls || exit /b 1
rem GrabTests: bin\TpacGrab.exe --mock over its stdio protocol (delayed windows, in-gate clipping, gain linearity, timing, noise, exit on stdin EOF)
call "%~dp0build.bat" test GrabTests || exit /b 1
if /i "%1"=="py" call "%~dp0build.bat" py -q || exit /b 1
if /i "%1"=="all" call "%~dp0build.bat" py -m "" -q || exit /b 1
echo ALL TESTS PASSED
exit /b 0
