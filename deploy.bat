@echo off
REM ===========================================================================
REM  Mp3DVis plugin deploy  (Mission Planner 1.3.83)
REM
REM  Usage:   deploy.bat                      -> finds Mission Planner automatically
REM           deploy.bat "D:\Mission Planner" -> deploys to that folder
REM  The MissionPlannerDir environment variable is used when no folder is given.
REM
REM  Build first (this also stages deploy\plugins\):
REM    dotnet build src\Mp3DVis.Plugin\Mp3DVis.Plugin.csproj -c Release
REM
REM  Resulting layout (Mission Planner only scans plugins\*.dll, so only the entry
REM  assembly sits in plugins\; everything private lives in plugins\Mp3DVis\):
REM    plugins\Mp3DVis.Plugin.dll
REM    plugins\Mp3DVis\Mp3DVis.Core.dll, Mp3DVis.Render.Web.dll,
REM                    Microsoft.Web.WebView2.Core.dll, Microsoft.Web.WebView2.WinForms.dll,
REM                    runtimes\win-x64|win-x86|win-arm64\native\WebView2Loader.dll, web\...
REM ===========================================================================
setlocal
set "MP=%~1"
if not defined MP set "MP=%MissionPlannerDir%"
for %%D in ("C:\Program Files (x86)\Mission Planner" "C:\Program Files\Mission Planner" "D:\Program Files (x86)\Mission Planner" "D:\Program Files\Mission Planner" "E:\Program Files (x86)\Mission Planner" "E:\Program Files\Mission Planner" "F:\Missionplanner") do if not defined MP if exist "%%~D\MissionPlanner.exe" set "MP=%%~D"
set "SRC=%~dp0deploy\plugins"
REM Backups go next to this script, NEVER inside the Mission Planner folder: MP resolves
REM plugin dependencies by searching its whole folder tree, so stale DLLs there can be loaded.
set "BK=%~dp0deploy_backup"

if not defined MP goto :nomp
if "%MP:~-1%"=="\" set "MP=%MP:~0,-1%"
if not exist "%MP%\MissionPlanner.exe" goto :nomp
if not exist "%SRC%\Mp3DVis.Plugin.dll" goto :nobuild
tasklist /FI "IMAGENAME eq MissionPlanner.exe" 2>nul | find /I "MissionPlanner.exe" >nul && goto :running

echo Mission Planner: "%MP%"
echo Backing up previous Mp3DVis files to "%BK%" ...
mkdir "%BK%" 2>nul
if exist "%MP%\plugins\Mp3DVis.Plugin.dll" copy /Y "%MP%\plugins\Mp3DVis.Plugin.dll" "%BK%\" >nul
if exist "%MP%\plugins\Mp3DVis" robocopy "%MP%\plugins\Mp3DVis" "%BK%\Mp3DVis" /E /NFL /NDL /NJH /NJS /NP >nul

REM Leftovers of the earlier flat layout. plugins\WebView2Loader.dll was an ARM64 build
REM (useless in the x64 Mission Planner process); plugins\web\ was the old web root.
if exist "%MP%\plugins\WebView2Loader.dll" move /Y "%MP%\plugins\WebView2Loader.dll" "%BK%\WebView2Loader.dll.from-plugins-root" >nul
if exist "%MP%\plugins\web\index.html" robocopy "%MP%\plugins\web" "%BK%\web-from-plugins-root" /E /MOVE /NFL /NDL /NJH /NJS /NP >nul
if exist "%MP%\plugins\Mp3DVis\Mp3DVis.Plugin.dll" move /Y "%MP%\plugins\Mp3DVis\Mp3DVis.Plugin.dll" "%BK%\Mp3DVis.Plugin.dll.from-subfolder" >nul

echo Copying plugin ...
if not exist "%MP%\plugins" mkdir "%MP%\plugins"
copy /Y "%SRC%\Mp3DVis.Plugin.dll" "%MP%\plugins\" >nul
if errorlevel 1 goto :copyfailed
if exist "%SRC%\Mp3DVis.Plugin.pdb" copy /Y "%SRC%\Mp3DVis.Plugin.pdb" "%MP%\plugins\" >nul
robocopy "%SRC%\Mp3DVis" "%MP%\plugins\Mp3DVis" /E /R:2 /W:2 /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 goto :copyfailed

echo.
echo Verifying:
for %%F in (Mp3DVis.Plugin.dll) do if exist "%MP%\plugins\%%F" (echo   OK      plugins\%%F) else (echo   MISSING plugins\%%F)
for %%F in (Mp3DVis.Core.dll Mp3DVis.Render.Web.dll Microsoft.Web.WebView2.Core.dll Microsoft.Web.WebView2.WinForms.dll runtimes\win-x64\native\WebView2Loader.dll web\index.html web\app\main.js web\app\map.js web\assets\aircraft.glb web\cesium\Cesium.js) do (
  if exist "%MP%\plugins\Mp3DVis\%%F" (echo   OK      plugins\Mp3DVis\%%F) else (echo   MISSING plugins\Mp3DVis\%%F)
)
echo.
echo Done. Start Mission Planner - the 3D panel appears in the Flight Data map.
echo Plugin log: %%LOCALAPPDATA%%\Mp3DVis\logs\mp3dvis.log
endlocal
exit /b 0

:nomp
echo ERROR: MissionPlanner.exe not found. Run:  deploy.bat "your Mission Planner folder"
endlocal
exit /b 1

:nobuild
echo ERROR: "%SRC%" not staged - build first.
endlocal
exit /b 1

:running
echo ERROR: close Mission Planner first.
endlocal
exit /b 1

:copyfailed
echo ERROR: copying to "%MP%\plugins" failed. If it is under Program Files, run this as administrator.
endlocal
exit /b 1
