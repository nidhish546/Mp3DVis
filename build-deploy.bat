@echo off
REM Build + deploy + (re)start Mission Planner in one go. Output also goes to build-deploy.log
REM Usage:  build-deploy.bat                      -> finds Mission Planner automatically
REM         build-deploy.bat "D:\Mission Planner" -> uses that folder
setlocal
cd /d "%~dp0"
set "LOG=%~dp0build-deploy.log"
set "MP=%~1"
if not defined MP set "MP=%MissionPlannerDir%"
for %%D in ("C:\Program Files (x86)\Mission Planner" "C:\Program Files\Mission Planner" "D:\Program Files (x86)\Mission Planner" "D:\Program Files\Mission Planner" "E:\Program Files (x86)\Mission Planner" "E:\Program Files\Mission Planner" "F:\Missionplanner") do if not defined MP if exist "%%~D\MissionPlanner.exe" set "MP=%%~D"
if not defined MP goto :nomp
if "%MP:~-1%"=="\" set "MP=%MP:~0,-1%"
if not exist "%MP%\MissionPlanner.exe" goto :nomp

echo Building against "%MP%" ...
echo ==== %DATE% %TIME% build ==== > "%LOG%"
dotnet build src\Mp3DVis.Plugin\Mp3DVis.Plugin.csproj -c Release -p:MissionPlannerDir="%MP%" >> "%LOG%" 2>&1
if errorlevel 1 goto :buildfailed
echo BUILD OK >> "%LOG%"

:waitmp
tasklist /FI "IMAGENAME eq MissionPlanner.exe" 2>nul | find /I "MissionPlanner.exe" >nul || goto :deploy
echo Waiting for Mission Planner to close...
timeout /t 2 >nul
goto :waitmp

:deploy
call "%~dp0deploy.bat" "%MP%" >> "%LOG%" 2>&1
if errorlevel 1 goto :deployfailed
echo DEPLOY OK >> "%LOG%"
echo Done. Starting Mission Planner.
start "" "%MP%\MissionPlanner.exe"
endlocal
exit /b 0

:nomp
echo ERROR: MissionPlanner.exe not found. Run:  build-deploy.bat "your Mission Planner folder"
pause
endlocal
exit /b 1

:buildfailed
echo BUILD FAILED >> "%LOG%"
echo BUILD FAILED - see build-deploy.log
pause
endlocal
exit /b 1

:deployfailed
echo DEPLOY FAILED >> "%LOG%"
echo DEPLOY FAILED - see build-deploy.log
pause
endlocal
exit /b 1
