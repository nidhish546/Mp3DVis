# Build, deploy and test

`<MP>` below means your Mission Planner folder, the one that contains `MissionPlanner.exe`.

## Build

```bat
dotnet build src\Mp3DVis.Plugin\Mp3DVis.Plugin.csproj -c Release
```

The project looks for Mission Planner in the usual install folders. If yours is somewhere else, either pass
the folder or set an environment variable, which the build and both scripts use:

```bat
dotnet build src\Mp3DVis.Plugin\Mp3DVis.Plugin.csproj -c Release -p:MissionPlannerDir="D:\Apps\Mission Planner"

setx MissionPlannerDir "D:\Apps\Mission Planner"
```

(`setx` takes effect in command prompts opened afterwards.)

The plugin build also writes the complete deployment tree to `deploy\plugins\`. Every build gets a unique
assembly version; `Directory.Build.props` explains why.

Optional test window that needs no Mission Planner and flies a synthetic sortie:

```bat
dotnet build src\Mp3DVis.Standalone\Mp3DVis.Standalone.csproj -c Release
src\Mp3DVis.Standalone\bin\Release\Mp3DVis.Standalone.exe
```

## Deploy

Close Mission Planner, then run `deploy.bat`, or `deploy.bat "<MP>"`. The result is:

```
<MP>\plugins\Mp3DVis.Plugin.dll                    the only file Mission Planner scans
<MP>\plugins\Mp3DVis\Mp3DVis.Core.dll
<MP>\plugins\Mp3DVis\Mp3DVis.Render.Web.dll
<MP>\plugins\Mp3DVis\Microsoft.Web.WebView2.Core.dll
<MP>\plugins\Mp3DVis\Microsoft.Web.WebView2.WinForms.dll
<MP>\plugins\Mp3DVis\runtimes\win-x64\native\WebView2Loader.dll    (also win-x86, win-arm64)
<MP>\plugins\Mp3DVis\web\index.html, app\, assets\, cesium\
```

The previous version is saved in `deploy_backup\` next to the script. **Never keep copies of Mp3DVis DLLs
anywhere inside the Mission Planner folder**, backups included. Mission Planner searches its whole folder tree
for plugin dependencies and can load an old copy.

To uninstall, close Mission Planner and delete `plugins\Mp3DVis.Plugin.dll` and `plugins\Mp3DVis\`.

### Publishing a binary release

Zip the contents of `deploy\plugins\` and attach the zip to a GitHub Release. Users extract it into
`<MP>\plugins\`. Windows can block DLLs from downloaded zips, so users should first right-click the zip,
open **Properties** and tick **Unblock**.

## Manual test procedure

1. **No vehicle.** Start Mission Planner. The panel appears at the bottom right of the Flight Data map with the
   aircraft parked and "NO VEHICLE CONNECTED".
2. **Panel.** Drag the title bar to move and an edge to resize. Try `□` (maximise), `⧉` (pop out), `✕` (hide),
   then right-click the map and choose **3D Flight View** to bring it back.
3. **Persistence.** Close and reopen Mission Planner. The layout should be the same.
4. **SITL.** In the Simulation tab, start a quadplane. The status turns LIVE and the camera flies to the aircraft.
5. **Motor test.** Run each motor in Mission Planner's Motor Test page. Only the matching rotor should spin.
   On a real vehicle, **remove all propellers first**.
6. **Attitude.** With the flight controller in hand: roll right lowers the right wing, pitch up raises the nose,
   and turning clockwise seen from above increases the heading. Press `C` for the numbers.
7. **Link loss.** Disconnect. The panel stays, the aircraft greys out and freezes with "TELEMETRY LOST".
   Reconnect and it resumes.
8. **Log playback.** Load a telemetry log and try play, pause, seek and end. A paused or finished log should hold
   its last frame.

## Automated tests

**Core tests** (motor layout, flight state, JSON):

```bat
dotnet run --project tests\Mp3DVis.Core.Tests -c Release
```

Set `MP3DVIS_MPDIR` to `<MP>` first to also check the real `APMotorLayout.json`.

**Interpolation test** (Node.js):

```bat
node tools\webtests\interpolation_test.mjs
```

**Browser tests** (Python 3). Build the plugin first, because the tests need the web folder from the build
output, which includes the aircraft model:

```bat
pip install -r tools\webtests\requirements.txt
playwright install chromium
python -m http.server 8765 -d src\Mp3DVis.Plugin\bin\Release\web
```

Then, in a second command prompt:

```bat
python tools\webtests\e2e_map_motor_test.py
python tools\webtests\e2e_map_motor_test.py --offline
python tools\webtests\e2e_renderer_test.py
```

`attest.html` and `attitude_probe.py` are the attitude calibration probe. To use them, copy `attest.html` into the
served web folder and run `python tools\webtests\attitude_probe.py attest.html`.

## How it works

```
Mission Planner (decoded telemetry and parameters)
  -> MissionPlannerTelemetrySource   read-only poll at 25 Hz, plugin thread
  -> VehicleState                    SI units, JSON
  -> Mp3DVisControl                  WebView2, UI thread
  -> bridge.js -> main.js            buffer and interpolation at display rate
  -> vehicle.js, cameraRig.js, map.js, visibility.js
```

**Altitude.** The aircraft is drawn at the terrain height at home plus the height above home. Both heights come
from the same elevation data, so it does not matter which vertical datum is used. The aircraft is never drawn
below the terrain, and it sits on the surface when the autopilot reports it is on the ground.

**Motors.** `SERVOn_FUNCTION` 33 to 40 and 82 to 85 give the output channel of each motor. `Q_FRAME_CLASS` and
`Q_FRAME_TYPE`, together with `APMotorLayout.json`, give its position and spin direction. The pusher is the channel
with function 70, 73 or 74.

**VTOL state.** The plugin uses `EXTENDED_SYS_STATE` when Mission Planner has it, then the real motor outputs, then
the flight mode. It never requests messages from the vehicle.

**Link loss.** Telemetry counts as live when the link is open and a valid packet arrived in the last 3 seconds.

**Map sources.** With `MAP.mode` set to `auto` in `config.js`, a local pack in `web/packs/default/` is used first, then
the online services, then a plain ellipsoid. `online` and `offline` force one or the other.

## Troubleshooting

| Problem | What to check |
|---|---|
| "Mission Planner not found" when building | Pass `-p:MissionPlannerDir="<MP>"` |
| Copying fails when deploying | Run as administrator if Mission Planner is under Program Files |
| No panel in Flight Data | Right-click the map and choose **3D Flight View**. Then read the plugin log |
| Message about WebView2 in the panel | Install the WebView2 Evergreen Runtime |
| Low-resolution globe, no terrain | No internet access, or a firewall blocks `server.arcgisonline.com` or `s3.amazonaws.com` |
| Very slow 3D view | No usable GPU, for example over Remote Desktop |
| Rotors do not follow the motors | Press `C` to see the motor mapping. Check `SERVOn_FUNCTION` and that servo outputs are streamed |

Logs: `%LOCALAPPDATA%\Mp3DVis\logs\mp3dvis.log`. The same lines are in Mission Planner's own log under `Mp3DVis`.
