# Mp3DVis: 3D Flight View for Mission Planner

A [Mission Planner](https://ardupilot.org/planner/) plugin that shows your vehicle live in 3D, on real
terrain and satellite imagery, inside the Flight Data map. The aircraft model is a VTOL quadplane
(four lift rotors and a pusher propeller), and everything that moves is driven by telemetry.

The plugin is **read-only**. It uses the telemetry Mission Planner has already decoded, opens no
connection of its own and never sends anything to the vehicle.

> This is a visual aid. Do not use it as a primary flight instrument or for navigation.

**New here? Go to [Setup, step by step](#setup-step-by-step).**

## Features

- 3D panel embedded in the Flight Data map: move, resize, maximise, pop out, hide. The layout is remembered.
- Live position, altitude, roll, pitch and yaw, interpolated for smooth motion on slow links.
- Each lift rotor follows its own servo output, so a Mission Planner motor test spins only the tested motor.
- Motor positions and spin directions come from the vehicle's frame parameters and Mission Planner's `APMotorLayout.json`.
- Terrain and satellite imagery with no API key or account.
- Chase, orbit, free, cockpit and tower cameras.
- VLOS / BVLOS view that blurs the scene beyond a set radius from home.
- Works with USB, serial, UDP, TCP, SITL and telemetry-log playback.

## Requirements

| To run | To build |
|---|---|
| Windows 10 or 11 | The same, plus: |
| Mission Planner 1.3.83 (the version it was tested with) | [.NET SDK 8.0](https://dotnet.microsoft.com/download) or Visual Studio 2022 with the .NET desktop workload |
| [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (already on most PCs) | Internet access on the first build, for NuGet |
| Internet access for imagery and terrain | |

## Setup, step by step

Run the commands in **Command Prompt** (press Start, type `cmd`, press Enter).

### Step 1: Install Mission Planner

If you don't have it yet, install it from the
[ArduPilot website](https://ardupilot.org/planner/docs/mission-planner-installation.html). Start it once, then close it.

### Step 2: Install the build tools

```bat
winget install --id Git.Git -e
winget install --id Microsoft.DotNet.SDK.8 -e
winget install --id Microsoft.EdgeWebView2Runtime -e
```

If winget says a package is already installed, carry on. If `winget` is not recognised, download the installers instead:
[Git](https://git-scm.com/download/win), [.NET SDK 8.0](https://dotnet.microsoft.com/download/dotnet/8.0),
[WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/).

### Step 3: Check the tools

**Close Command Prompt and open a new one**, so that it finds the new tools. If Mission Planner is under
`C:\Program Files` or `C:\Program Files (x86)`, right-click Command Prompt and choose **Run as administrator**, because
Windows protects those folders. Then run:

```bat
git --version
dotnet --list-sdks
```

Both should print a version, and the second list should include one that starts with `8.0` or higher.

### Step 4: Download the code

```bat
cd /d "%USERPROFILE%"
git clone https://github.com/YOUR-NAME/YOUR-REPO.git Mp3DVis
cd Mp3DVis
```

### Step 5: Build and install the plugin

Close Mission Planner, then run:

```bat
build-deploy.bat
```

This builds the plugin, copies it into Mission Planner's `plugins` folder and starts Mission Planner. The first build
needs internet access.

If it says `MissionPlanner.exe not found`, give it the folder that contains `MissionPlanner.exe`:

```bat
build-deploy.bat "D:\Apps\Mission Planner"
```

If it says the build or deploy failed, open the log to see why:

```bat
notepad build-deploy.log
```

### Step 6: Check that it works

1. In Mission Planner, open **Flight Data**. The 3D panel appears at the bottom right of the map with
   "NO VEHICLE CONNECTED".
2. If it is not there, right-click the map and choose **3D Flight View**.
3. Connect your vehicle, or start a quadplane in the **Simulation** tab. The status changes to LIVE and the camera
   flies to the aircraft.

### Install by hand (instead of step 5)

Use your own Mission Planner folder in both commands:

```bat
dotnet build src\Mp3DVis.Plugin\Mp3DVis.Plugin.csproj -c Release -p:MissionPlannerDir="C:\Program Files (x86)\Mission Planner"
deploy.bat "C:\Program Files (x86)\Mission Planner"
```

Then start Mission Planner.

### Update to a new version

Close Mission Planner, then run:

```bat
cd /d "%USERPROFILE%\Mp3DVis"
git pull
build-deploy.bat
```

### Uninstall

Close Mission Planner, then run these with your own Mission Planner folder:

```bat
del "C:\Program Files (x86)\Mission Planner\plugins\Mp3DVis.Plugin.dll"
del "C:\Program Files (x86)\Mission Planner\plugins\Mp3DVis.Plugin.pdb"
rmdir /s /q "C:\Program Files (x86)\Mission Planner\plugins\Mp3DVis"
```

For the test procedure and troubleshooting, see [docs/BUILD-AND-DEPLOY.md](docs/BUILD-AND-DEPLOY.md).

## Use

1. Open **Flight Data**. The panel appears at the bottom right of the map.
2. Connect to a vehicle or SITL. The camera flies to the aircraft once and then follows it.
3. If the panel is hidden, right-click the map and choose **3D Flight View**.

| Control | Action |
|---|---|
| Drag / mouse wheel | Orbit / zoom |
| `1` `2` `3` `4` `5` | Chase, cockpit, orbit, tower, free camera |
| `R` | Re-center on the aircraft |
| `C` | Calibration overlay (attitude, height, motor mapping) |
| `≡` on the title bar | Camera, visibility, reset layout, developer tools |

## Repository layout

```
Mp3DVis.sln
Directory.Build.props          unique assembly version for every build
build-deploy.bat, deploy.bat   build and install scripts
assets/                        aircraft.glb and its dimensions
src/
  Mp3DVis.Core/                telemetry model and flight-state logic (no Mission Planner dependency)
  Mp3DVis.Render.Web/          WebView2 control, plus web/ with the 3D page and CesiumJS
  Mp3DVis.Plugin/              Mission Planner plugin entry point, panel and telemetry reader
  Mp3DVis.Standalone/          test window that runs without Mission Planner
tests/Mp3DVis.Core.Tests/      core tests
tools/                         model inspector and browser tests
docs/                          build guide and model conventions
```

Renderer settings (map sources, camera, model, motor directions) are all in
`src/Mp3DVis.Render.Web/web/app/config.js`.

## Status and limitations

- Tested in Mission Planner 1.3.83 with the ArduPlane quadplane SITL. **Not yet verified on a real aircraft.**
  Check attitude, altitude and motor mapping on the bench first.
- The telemetry-log playback fix (pause and end of log) has been compiled but not yet tested with a real log.
- Without internet you get a low-resolution globe with no terrain relief. Local terrain and imagery packs
  are supported by the code, but none are included.
- Rotor speed is derived from servo output (PWM), not measured RPM.
- Terrain data has a resolution of about 30 m and contains no buildings or trees.

## Licence

GNU General Public License v3.0, see [LICENSE](LICENSE). Mission Planner, which the plugin links against,
is also GPLv3. Bundled and online third-party components are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

This project is not affiliated with or endorsed by ArduPilot or Mission Planner.
